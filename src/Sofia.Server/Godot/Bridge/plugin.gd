@tool
extends EditorPlugin

# Live editor bridge for the Sofia agent harness.
#
# The plugin DIALS OUT to the Sofia server over loopback TCP (nothing listens inside the project), after reading
# host/port/token from `bridge.json` next to this file. Every editor API call runs in `_process`, i.e. on the
# editor's main thread, and all scene mutations go through the editor's undo/redo manager.
#
# Wire format: newline-delimited JSON.
#   plugin -> server  {"t":"hello","protocol":1,"token":"...","project":"D:/proj","engine":"4.7.2.stable.mono"}
#   server -> plugin  {"t":"welcome","protocol":1}
#   server -> plugin  {"id":"7","op":"scene.tree","params":{...}}
#   plugin -> server  {"id":"7","ok":true,"result":{...}} | {"id":"7","ok":false,"error":{"code":"no_scene","message":"..."}}

const Commands := preload("res://addons/sofia_bridge/commands.gd")
const CONFIG_PATH := "res://addons/sofia_bridge/bridge.json"
const PROTOCOL := 1
const DEFAULT_PORT := 6515
const MAX_LINE := 4 * 1024 * 1024
const RECONNECT_MIN_MS := 1000
const RECONNECT_MAX_MS := 10000

var _commands = Commands.new()
var _peer: StreamPeerTCP = null
var _connecting := false
var _handshake := false
var _handshake_deadline := 0
var _next_attempt := 0
var _backoff := RECONNECT_MIN_MS
var _in_buffer: PackedByteArray = PackedByteArray()
var _out_buffer: PackedByteArray = PackedByteArray()
var _host := "127.0.0.1"
var _port := DEFAULT_PORT
var _token := ""


func _enter_tree() -> void:
	_load_config()
	print("[sofia] bridge ready: will connect to %s:%d" % [_host, _port])
	set_process(true)


func _exit_tree() -> void:
	_disconnect()
	set_process(false)


func _load_config() -> void:
	var parsed = null
	if FileAccess.file_exists(CONFIG_PATH):
		var file := FileAccess.open(CONFIG_PATH, FileAccess.READ)
		if file != null:
			parsed = JSON.parse_string(file.get_as_text())
			file.close()
	if typeof(parsed) == TYPE_DICTIONARY:
		_host = String(parsed.get("host", _host))
		_port = int(parsed.get("port", _port))
		_token = String(parsed.get("token", _token))
	var env_port := OS.get_environment("SOFIA_GODOT_BRIDGE_PORT")
	if not env_port.is_empty():
		_port = int(env_port)
	var env_token := OS.get_environment("SOFIA_GODOT_BRIDGE_TOKEN")
	if not env_token.is_empty():
		_token = env_token


func _process(_delta: float) -> void:
	if _peer == null:
		_maybe_connect()
		return

	_peer.poll()
	var status := _peer.get_status()

	if _connecting:
		if status == StreamPeerTCP.STATUS_CONNECTED:
			_connecting = false
			_peer.set_no_delay(true)
			_send({
				"t": "hello",
				"protocol": PROTOCOL,
				"token": _token,
				"project": ProjectSettings.globalize_path("res://"),
				"engine": Engine.get_version_info()["string"],
				"plugin": "0.1.0",
			})
			_handshake_deadline = Time.get_ticks_msec() + 8000
			print("[sofia] connected to %s:%d" % [_host, _port])
		elif status == StreamPeerTCP.STATUS_ERROR or status == StreamPeerTCP.STATUS_NONE:
			_disconnect()
		return

	if status != StreamPeerTCP.STATUS_CONNECTED:
		_disconnect()
		return

	if Time.get_ticks_msec() > _handshake_deadline and not _handshake:
		print("[sofia] handshake timed out")
		_disconnect()
		return

	_read_available()
	_flush_out()


func _maybe_connect() -> void:
	if Time.get_ticks_msec() < _next_attempt:
		return
	_peer = StreamPeerTCP.new()
	var error := _peer.connect_to_host(_host, _port)
	if error != OK:
		_disconnect()
		return
	_connecting = true
	_handshake = false
	_in_buffer = PackedByteArray()
	_out_buffer = PackedByteArray()


func _disconnect() -> void:
	if _peer != null:
		_peer.disconnect_from_host()
		_peer = null
	_connecting = false
	_handshake = false
	_in_buffer = PackedByteArray()
	_out_buffer = PackedByteArray()
	_next_attempt = Time.get_ticks_msec() + _backoff
	_backoff = mini(_backoff * 2, RECONNECT_MAX_MS)


func _read_available() -> void:
	var available := _peer.get_available_bytes()
	if available <= 0:
		return
	var chunk: Array = _peer.get_partial_data(available)
	if int(chunk[0]) != OK:
		_disconnect()
		return
	var data: PackedByteArray = chunk[1]
	_in_buffer.append_array(data)
	if _in_buffer.size() > MAX_LINE:
		print("[sofia] dropping oversized line")
		_in_buffer = PackedByteArray()
		return

	var start := 0
	for index in _in_buffer.size():
		if _in_buffer[index] != 10:
			continue
		var line := _in_buffer.slice(start, index).get_string_from_utf8()
		start = index + 1
		if not line.strip_edges().is_empty():
			_handle_line(line)
	_in_buffer = _in_buffer.slice(start)


func _handle_line(line: String) -> void:
	var message = JSON.parse_string(line)
	if typeof(message) != TYPE_DICTIONARY:
		print("[sofia] ignored non-object message")
		return

	var kind := String(message.get("t", ""))
	if not _handshake:
		if kind == "welcome":
			_handshake = true
			_backoff = RECONNECT_MIN_MS
			print("[sofia] bridge session open")
		elif kind == "error":
			print("[sofia] bridge refused the session: " + JSON.stringify(message.get("error", {})))
			_disconnect()
		return

	if kind == "event":
		return

	var id = message.get("id")
	var op := String(message.get("op", ""))
	var params = message.get("params", {})
	if typeof(params) != TYPE_DICTIONARY:
		params = {}
	var response := _commands.handle(op, params)
	response["id"] = id
	_send(response)


func _send(message: Dictionary) -> void:
	if _peer == null:
		return
	_out_buffer.append_array((JSON.stringify(message) + "\n").to_utf8_buffer())
	_flush_out()


func _flush_out() -> void:
	if _peer == null or _out_buffer.is_empty():
		return
	var result: Array = _peer.put_partial_data(_out_buffer)
	if int(result[0]) != OK:
		_disconnect()
		return
	var written := int(result[1])
	if written > 0:
		_out_buffer = _out_buffer.slice(written)
