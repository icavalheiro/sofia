#!/usr/bin/env -S godot --headless --script
extends SceneTree

# Headless scene operations for the Sofia `godot` tool.
#
#   godot --headless --path <project> --script <this file> <operation> '<json params>'
#
# The script prints human readable progress on stdout/stderr and exactly one
# machine readable result line:
#
#   __SOFIA__ {"ok":true,"data":{...}}
#   __SOFIA__ {"ok":false,"error":"..."}
#
# It exits with 0 on success and 1 on failure, so the caller never has to guess
# from stderr text. Operations never write scene text by hand: PackedScene +
# ResourceSaver let the engine serialize the .tscn itself.

const RESULT_PREFIX := "__SOFIA__ "
const MAX_TREE_NODES := 4000

var _operation := ""
var _params: Dictionary = {}


func _init() -> void:
	var args := OS.get_cmdline_args()
	if not _parse_args(args):
		quit(1)
		return

	match _operation:
		"create_scene":
			_emit(_create_scene())
		"add_node":
			_emit(_add_node())
		"set_property":
			_emit(_set_property())
		"remove_node":
			_emit(_remove_node())
		"tree":
			_emit(_tree())
		"load_sprite":
			_emit(_load_sprite())
		"save_scene":
			_emit(_save_scene())
		"export_mesh_library":
			_emit(_export_mesh_library())
		"get_uid":
			_emit(_get_uid())
		"resave_resources":
			_emit(_resave_resources())
		_:
			_fail("Unknown operation: " + _operation)


# --- plumbing ---------------------------------------------------------------


func _parse_args(args: PackedStringArray) -> bool:
	var start := -1
	for i in args.size():
		if args[i] == "--script" and i + 3 < args.size():
			start = i + 2
			break
	if start < 0:
		var sep := args.find("--")
		if sep >= 0 and sep + 2 < args.size():
			start = sep + 1
	if start < 0:
		_fail("Usage: godot --headless --script <script> <operation> '<json params>'")
		return false
	_operation = args[start]
	var raw := args[start + 1]
	var json := JSON.new()
	if json.parse(raw) != OK:
		_fail("Invalid JSON parameters: %s (%s)" % [raw, json.get_error_message()])
		return false
	var parsed = json.get_data()
	if typeof(parsed) != TYPE_DICTIONARY:
		_fail("JSON parameters must be an object.")
		return false
	_params = parsed
	return true


func _fail(message: String) -> void:
	printerr("[ERROR] " + message)
	print(RESULT_PREFIX + JSON.stringify({"ok": false, "error": message}))
	quit(1)


func _emit(result: Dictionary) -> void:
	if result.has("error"):
		_fail(String(result["error"]))
		return
	result.erase("error")
	print(RESULT_PREFIX + JSON.stringify({"ok": true, "data": result}))
	quit(0)


func _param(name: String, fallback: Variant = "") -> Variant:
	return _params.get(name, fallback)


func _require(name: String) -> Variant:
	var value = _params.get(name, null)
	if value == null or (typeof(value) == TYPE_STRING and String(value).is_empty()):
		_fail("Missing required parameter '%s'." % name)
		return null
	return value


# --- paths and scenes -------------------------------------------------------


func _to_res(path: String) -> String:
	var value := path.strip_edges()
	if value.begins_with("res://") or value.begins_with("uid://"):
		return value
	if value.is_absolute_path():
		var localized := ProjectSettings.localize_path(value)
		if localized.begins_with("res://"):
			return localized
		return value
	return "res://" + value.trim_prefix("/")


func _load_scene(scene_path: String) -> Dictionary:
	var res_path := _to_res(scene_path)
	if not res_path.begins_with("res://"):
		return {"error": "Scene path is outside the project: " + scene_path}
	if not FileAccess.file_exists(res_path):
		return {"error": "Scene file does not exist: " + scene_path}
	var packed := load(res_path) as PackedScene
	if packed == null:
		return {"error": "Not a loadable scene (expected .tscn/.scn): " + scene_path}
	var root := packed.instantiate()
	if root == null:
		return {"error": "Could not instantiate scene: " + scene_path}
	return {"root": root, "res": res_path}


func _write_scene(root: Node, res_path: String) -> Dictionary:
	var dir := res_path.get_base_dir()
	if dir != "res://" and not DirAccess.dir_exists_absolute(ProjectSettings.globalize_path(dir)):
		var made := DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(dir))
		if made != OK:
			return {"error": "Could not create directory %s (error %d)" % [dir, made]}
	var packed := PackedScene.new()
	var packed_error := packed.pack(root)
	if packed_error != OK:
		return {"error": "Failed to pack scene (error %d)" % packed_error}
	var save_error := ResourceSaver.save(packed, res_path)
	if save_error != OK:
		return {"error": "Failed to save scene %s (error %d)" % [res_path, save_error]}
	return {"saved": res_path, "absolute_path": ProjectSettings.globalize_path(res_path)}


func _resolve_node(root: Node, raw_path: String) -> Node:
	var path := raw_path.strip_edges()
	if path == "" or path == "." or path == "root":
		return root
	if path.begins_with("/root/"):
		path = path.substr(6)
	elif path.begins_with("root/"):
		path = path.substr(5)
	elif path.begins_with("/"):
		path = path.substr(1)
	if path == String(root.name):
		return root
	var first := path.split("/")[0]
	if first == String(root.name):
		path = path.substr(path.find("/") + 1)
	return root.get_node_or_null(path)


func _relative_path(root: Node, node: Node) -> String:
	var parts: Array[String] = []
	var current := node
	while current != null and current != root:
		parts.push_front(String(current.name))
		current = current.get_parent()
	if current == null:
		return String(node.get_path())
	return "/".join(parts)


# --- node creation and typed properties -------------------------------------


func _instantiate_class(class_name_value: String) -> Node:
	if class_name_value.is_empty():
		return null
	if ClassDB.class_exists(class_name_value):
		if not ClassDB.can_instantiate(class_name_value):
			return null
		return ClassDB.instantiate(class_name_value) as Node
	# Project `class_name` script (never a raw res:// path).
	for entry in ProjectSettings.get_global_class_list():
		if String(entry.get("class", "")) == class_name_value:
			var script := load(String(entry.get("path", ""))) as Script
			if script != null:
				return script.new() as Node
	return null


func _instantiate_resource(class_name_value: String) -> Variant:
	if class_name_value.is_empty():
		return null
	if ClassDB.class_exists(class_name_value) and ClassDB.can_instantiate(class_name_value):
		var instance = ClassDB.instantiate(class_name_value)
		if instance is Resource:
			return instance
	return null


func _looks_like_variant(value: String) -> bool:
	if value.begins_with('&"') or value.begins_with('^"'):
		return true
	var paren := value.find("(")
	if paren <= 0:
		return false
	var head := value.substr(0, paren).strip_edges()
	if head.is_empty():
		return false
	for i in head.length():
		var c := head[i]
		var ok := c == "_" or (c >= "A" and c <= "Z") or (c >= "a" and c <= "z") or (i > 0 and c >= "0" and c <= "9")
		if not ok:
			return false
	return true


func _decode_value(raw: Variant) -> Variant:
	if typeof(raw) == TYPE_STRING:
		var text: String = raw
		if text.begins_with("res://") or text.begins_with("uid://"):
			var resource := load(text)
			return raw if resource == null else resource
		if _looks_like_variant(text):
			var parsed = str_to_var(text)
			if parsed != null:
				return parsed
		return raw
	if typeof(raw) == TYPE_DICTIONARY and raw.has("__type"):
		return _build_typed(String(raw["__type"]), raw.get("value"))
	return raw


func _build_typed(type_name: String, value: Variant) -> Variant:
	var args: Array = []
	if typeof(value) == TYPE_ARRAY:
		args = value
	match type_name:
		"Vector2":
			return Vector2(float(args[0]), float(args[1]))
		"Vector2i":
			return Vector2i(int(args[0]), int(args[1]))
		"Vector3":
			return Vector3(float(args[0]), float(args[1]), float(args[2]))
		"Vector3i":
			return Vector3i(int(args[0]), int(args[1]), int(args[2]))
		"Vector4":
			return Vector4(float(args[0]), float(args[1]), float(args[2]), float(args[3]))
		"Color":
			if args.size() == 3:
				return Color(float(args[0]), float(args[1]), float(args[2]))
			return Color(float(args[0]), float(args[1]), float(args[2]), float(args[3]))
		"Rect2":
			return Rect2(float(args[0]), float(args[1]), float(args[2]), float(args[3]))
		"NodePath":
			return NodePath(String(value))
		"StringName":
			return StringName(String(value))
		"Quaternion":
			return Quaternion(float(args[0]), float(args[1]), float(args[2]), float(args[3]))
		_:
			return value


func _coerce_enum(value: Variant, info: Dictionary) -> Variant:
	if int(info.get("hint", 0)) != PROPERTY_HINT_ENUM:
		return value
	var options := String(info.get("hint_string", "")).split(",")
	if typeof(value) == TYPE_STRING:
		var wanted: String = value
		if wanted.is_valid_int():
			return int(wanted)
		for i in options.size():
			var label := options[i].strip_edges()
			if label.split(":")[0].strip_edges() == wanted or label == wanted:
				return i
	return value


func _apply_properties(node: Node, properties: Dictionary) -> Array:
	var warnings: Array = []
	var known := {}
	for entry in node.get_property_list():
		known[String(entry["name"])] = entry

	for key in properties.keys():
		var property := String(key)
		var raw = properties[key]

		if property == "script":
			var script = _decode_value(raw)
			if script is Script:
				node.set_script(script)
			elif script is String and String(script).is_empty():
				node.set_script(null)
			else:
				warnings.append("script: expected a Script resource path (e.g. res://player.gd)")
			continue

		if not known.has(property):
			warnings.append("%s: this node has no such property" % property)
			continue

		var info: Dictionary = known[property]
		var expected := int(info.get("type", TYPE_NIL))
		var value = _coerce_enum(_decode_value(raw), info)
		if expected == TYPE_OBJECT and typeof(value) == TYPE_STRING:
			var resource = _instantiate_resource(String(value))
			if resource == null:
				warnings.append("%s: unknown resource class (pass a res:// path or a built-in resource class name)" % property)
				continue
			value = resource
		node.set(property, value)
		var actual := typeof(node.get(property))
		if expected != TYPE_NIL and actual != expected:
			warnings.append("%s: value not applied (expected %s, got %s)" % [
				property, type_string(expected), type_string(actual),
			])
		else:
			print("[INFO] %s = %s" % [property, str(node.get(property))])
	return warnings


func _variant_to_text(value: Variant) -> Variant:
	match typeof(value):
		TYPE_OBJECT:
			var object := value as Object
			if object == null:
				return null
			if object is Resource and String(object.resource_path) != "":
				return String(object.resource_path)
			return "<%s>" % object.get_class()
		TYPE_ARRAY, TYPE_DICTIONARY, TYPE_STRING, TYPE_INT, TYPE_FLOAT, TYPE_BOOL:
			return value
		_:
			return str(value)


func _dump_properties(node: Node, max_properties: int) -> Dictionary:
	var output := {}
	var count := 0
	for entry in node.get_property_list():
		var usage := int(entry.get("usage", 0))
		if (usage & PROPERTY_USAGE_STORAGE) == 0:
			continue
		if (usage & (PROPERTY_USAGE_CATEGORY | PROPERTY_USAGE_GROUP | PROPERTY_USAGE_SUBGROUP)) != 0:
			continue
		if int(entry.get("type", TYPE_NIL)) == TYPE_NIL:
			continue
		var property := String(entry["name"])
		if property == "script" or property.begins_with("_"):
			continue
		if count >= max_properties:
			break
		output[property] = _variant_to_text(node.get(property))
		count += 1
	return output


func _dump_node(root: Node, node: Node, depth: int, max_depth: int, budget: Dictionary, with_properties: bool) -> Dictionary:
	budget["count"] = int(budget["count"]) + 1
	var out := {
		"name": String(node.name),
		"type": node.get_class(),
		"path": _relative_path(root, node),
		"owner": null,
		"children": [],
	}
	if node.owner != null:
		out["owner"] = "." if node.owner == root else _relative_path(root, node.owner)
	var script: Script = node.get_script()
	if script is Resource and String(script.resource_path) != "":
		out["script"] = String(script.resource_path)
	if with_properties:
		out["properties"] = _dump_properties(node, 24)
	if depth < max_depth:
		for child in node.get_children():
			if int(budget["count"]) >= int(budget["max"]):
				out["truncated"] = true
				break
			out["children"].append(_dump_node(root, child, depth + 1, max_depth, budget, with_properties))
	return out


# --- operations -------------------------------------------------------------


func _create_scene() -> Dictionary:
	var scene_path = _require("scene_path")
	if scene_path == null:
		return {"error": "scene_path is required"}
	var root_type = _require("root_node_type")
	if root_type == null:
		return {"error": "root_node_type is required"}
	var res_path := _to_res(String(scene_path))
	if not res_path.begins_with("res://"):
		return {"error": "Scene path must be inside the project: " + String(scene_path)}

	var root := _instantiate_class(String(root_type))
	if root == null:
		return {"error": "Unknown or non-instantiable node type '%s' (pass a built-in class or a project class_name)." % String(root_type)}
	root.name = String(_param("root_node_name", String(root_type)))

	var properties = _param("properties", {})
	var warnings: Array = []
	if typeof(properties) == TYPE_DICTIONARY and not properties.is_empty():
		warnings = _apply_properties(root, properties)
	var script_path = _param("root_node_script", "")
	if typeof(script_path) == TYPE_STRING and not String(script_path).is_empty():
		var script := load(_to_res(String(script_path))) as Script
		if script == null:
			root.free()
			return {"error": "Could not load script: " + String(script_path)}
		root.set_script(script)

	var saved := _write_scene(root, res_path)
	var root_name := String(root.name)
	root.free()
	if saved.has("error"):
		return saved
	return {
		"scene": res_path,
		"absolute_path": saved.get("absolute_path", ""),
		"root_type": String(root_type),
		"root_name": root_name,
		"warnings": warnings,
	}


func _add_node() -> Dictionary:
	var scene_path = _require("scene_path")
	if scene_path == null:
		return {"error": "scene_path is required"}
	var node_type = _require("node_type")
	if node_type == null:
		return {"error": "node_type is required"}

	var loaded := _load_scene(String(scene_path))
	if loaded.has("error"):
		return loaded
	var root: Node = loaded["root"]

	var parent := _resolve_node(root, String(_param("parent_node_path", "root")))
	if parent == null:
		root.free()
		return {"error": "Parent node not found: %s" % String(_param("parent_node_path", "root"))}

	var node := _instantiate_class(String(node_type))
	if node == null:
		root.free()
		return {"error": "Unknown or non-instantiable node type '%s' (pass a built-in class or a project class_name)." % String(node_type)}
	node.name = String(_param("node_name", String(node_type)))

	var properties = _param("properties", {})
	var warnings: Array = []
	if typeof(properties) == TYPE_DICTIONARY and not properties.is_empty():
		warnings = _apply_properties(node, properties)

	parent.add_child(node, true)
	node.owner = root
	var index = _param("index", -1)
	if int(index) >= 0:
		parent.move_child(node, int(index))

	var saved := _write_scene(root, String(loaded["res"]))
	var node_path := _relative_path(root, node)
	var final_name := String(node.name)
	root.free()
	if saved.has("error"):
		return saved
	return {
		"scene": saved.get("saved", ""),
		"node_path": node_path,
		"name": final_name,
		"type": String(node_type),
		"parent": _param("parent_node_path", "root"),
		"warnings": warnings,
	}


func _set_property() -> Dictionary:
	var loaded := _load_scene(String(_require("scene_path")))
	if loaded.has("error"):
		return loaded
	var root: Node = loaded["root"]
	var node := _resolve_node(root, String(_require("node_path")))
	if node == null:
		root.free()
		return {"error": "Node not found: " + String(_param("node_path", ""))}
	var properties = _param("properties", {})
	if typeof(properties) != TYPE_DICTIONARY or properties.is_empty():
		root.free()
		return {"error": "properties must be a non-empty object of property name -> value."}
	var warnings := _apply_properties(node, properties)
	var saved := _write_scene(root, String(loaded["res"]))
	var node_path := _relative_path(root, node)
	root.free()
	if saved.has("error"):
		return saved
	return {"scene": saved.get("saved", ""), "node": node_path, "applied": properties.keys(), "warnings": warnings}


func _remove_node() -> Dictionary:
	var loaded := _load_scene(String(_require("scene_path")))
	if loaded.has("error"):
		return loaded
	var root: Node = loaded["root"]
	var node := _resolve_node(root, String(_require("node_path")))
	if node == null:
		root.free()
		return {"error": "Node not found: " + String(_param("node_path", ""))}
	if node == root:
		root.free()
		return {"error": "Refusing to remove the scene root."}
	var node_path := _relative_path(root, node)
	node.get_parent().remove_child(node)
	node.free()
	var saved := _write_scene(root, String(loaded["res"]))
	root.free()
	if saved.has("error"):
		return saved
	return {"scene": saved.get("saved", ""), "removed": node_path}


func _tree() -> Dictionary:
	var loaded := _load_scene(String(_require("scene_path")))
	if loaded.has("error"):
		return loaded
	var root: Node = loaded["root"]
	var budget := {"count": 0, "max": int(_param("max_nodes", MAX_TREE_NODES))}
	var with_properties := bool(_param("properties", false))
	var tree := _dump_node(root, root, 0, int(_param("depth", 6)), budget, with_properties)
	var total := int(budget["count"])
	root.free()
	return {"scene": String(loaded["res"]), "nodes": total, "root": tree}


func _load_sprite() -> Dictionary:
	var scene_path = _require("scene_path")
	var node_path = _require("node_path")
	var texture_path = _require("texture_path")
	if scene_path == null or node_path == null or texture_path == null:
		return {"error": "scene_path, node_path and texture_path are required"}
	var loaded := _load_scene(String(scene_path))
	if loaded.has("error"):
		return loaded
	var root: Node = loaded["root"]
	var node := _resolve_node(root, String(node_path))
	if node == null:
		root.free()
		return {"error": "Node not found: " + String(node_path)}
	if not (node is Sprite2D or node is Sprite3D or node is TextureRect):
		root.free()
		return {"error": "Node is not sprite-compatible: %s (%s). Use Sprite2D, Sprite3D or TextureRect." % [String(node_path), node.get_class()]}
	var texture_res := _to_res(String(texture_path))
	if not FileAccess.file_exists(texture_res):
		root.free()
		return {"error": "Texture file does not exist: " + String(texture_path) + " (import the asset first, e.g. open the editor once)"}
	var texture := load(texture_res)
	if texture == null:
		root.free()
		return {"error": "Could not load texture: " + texture_res + " (it may not be imported yet)"}
	node.set("texture", texture)
	var saved := _write_scene(root, String(loaded["res"]))
	root.free()
	if saved.has("error"):
		return saved
	return {"scene": saved.get("saved", ""), "node": String(node_path), "texture": texture_res}


func _save_scene() -> Dictionary:
	var loaded := _load_scene(String(_require("scene_path")))
	if loaded.has("error"):
		return loaded
	var root: Node = loaded["root"]
	var target: String = String(loaded["res"])
	var new_path = _param("new_path", "")
	if typeof(new_path) == TYPE_STRING and not String(new_path).is_empty():
		target = _to_res(String(new_path))
		if not target.begins_with("res://"):
			root.free()
			return {"error": "new_path must be inside the project: " + String(new_path)}
	var saved := _write_scene(root, target)
	root.free()
	return saved


func _export_mesh_library() -> Dictionary:
	var scene_path = _require("scene_path")
	var output_path = _require("output_path")
	if scene_path == null or output_path == null:
		return {"error": "scene_path and output_path are required"}
	var loaded := _load_scene(String(scene_path))
	if loaded.has("error"):
		return loaded
	var root: Node = loaded["root"]

	var wanted: Array = []
	var raw_names = _param("mesh_item_names", [])
	if typeof(raw_names) == TYPE_ARRAY:
		for name in raw_names:
			wanted.append(String(name))

	var library := MeshLibrary.new()
	var item_id := 0
	var items: Array = []
	for child in root.get_children():
		if not wanted.is_empty() and not wanted.has(String(child.name)):
			continue
		var mesh_instance := child as MeshInstance3D
		if mesh_instance == null:
			var descendants := child.find_children("*", "MeshInstance3D", true, false)
			if not descendants.is_empty():
				mesh_instance = descendants[0] as MeshInstance3D
		if mesh_instance == null or mesh_instance.mesh == null:
			continue
		library.create_item(item_id)
		library.set_item_name(item_id, String(child.name))
		library.set_item_mesh(item_id, mesh_instance.mesh)
		var shapes: Array = []
		for candidate in child.find_children("*", "CollisionShape3D", true, false):
			var shape_node := candidate as CollisionShape3D
			if shape_node != null and shape_node.shape != null:
				shapes.append(shape_node.shape)
				break
		if not shapes.is_empty():
			library.set_item_shapes(item_id, shapes)
		items.append(String(child.name))
		item_id += 1
	root.free()

	if item_id == 0:
		return {"error": "No MeshInstance3D with a mesh found in the scene (direct children of the root are scanned)."}

	var res_path := _to_res(String(output_path))
	if not res_path.begins_with("res://"):
		return {"error": "output_path must be inside the project: " + String(output_path)}
	var dir := res_path.get_base_dir()
	if dir != "res://" and not DirAccess.dir_exists_absolute(ProjectSettings.globalize_path(dir)):
		DirAccess.make_dir_recursive_absolute(ProjectSettings.globalize_path(dir))
	var save_error := ResourceSaver.save(library, res_path)
	if save_error != OK:
		return {"error": "Failed to save MeshLibrary %s (error %d)" % [res_path, save_error]}
	return {"output": res_path, "absolute_path": ProjectSettings.globalize_path(res_path), "items": items}


func _get_uid() -> Dictionary:
	var file_path = _require("file_path")
	if file_path == null:
		return {"error": "file_path is required"}
	var res_path := _to_res(String(file_path))
	if not res_path.begins_with("res://"):
		return {"error": "file_path must be inside the project: " + String(file_path)}
	if not FileAccess.file_exists(res_path):
		return {"error": "File does not exist: " + res_path}

	# Godot 4.4+: ask the engine (works even before the .uid sidecar is written).
	if ResourceLoader.has_method("get_resource_uid"):
		var id: int = ResourceLoader.get_resource_uid(res_path)
		if id != -1:
			return {"file": res_path, "uid": ResourceUID.id_to_text(id), "source": "engine"}

	var sidecar := res_path + ".uid"
	if FileAccess.file_exists(sidecar):
		var handle := FileAccess.open(sidecar, FileAccess.READ)
		if handle != null:
			var text := handle.get_as_text().strip_edges()
			handle.close()
			if not text.is_empty():
				return {"file": res_path, "uid": text, "source": "sidecar"}

	return {"file": res_path, "uid": "", "exists": false, "message": "No UID yet; run resave_resources (editor must have imported the project)."}


func _resave_resources() -> Dictionary:
	var scenes := _find_files("res://", [".tscn", ".tres"])
	var scripts := _find_files("res://", [".gd", ".gdshader", ".shader"])
	var scenes_saved := 0
	var scenes_failed := 0
	for scene_path in scenes:
		var resource := load(scene_path)
		if resource == null:
			printerr("[WARN] Could not load: " + scene_path)
			scenes_failed += 1
			continue
		if ResourceSaver.save(resource, scene_path) == OK:
			scenes_saved += 1
		else:
			printerr("[WARN] Could not save: " + scene_path)
			scenes_failed += 1

	var generated := 0
	var scripts_failed := 0
	for script_path in scripts:
		if FileAccess.file_exists(script_path + ".uid"):
			continue
		var resource := load(script_path)
		if resource == null:
			scripts_failed += 1
			continue
		# Saving the resource lets the engine write its .uid sidecar.
		if ResourceSaver.save(resource, script_path) == OK:
			generated += 1
		else:
			scripts_failed += 1

	return {
		"scenes_found": scenes.size(),
		"scenes_saved": scenes_saved,
		"scenes_failed": scenes_failed,
		"scripts_scanned": scripts.size(),
		"uids_generated": generated,
		"scripts_failed": scripts_failed,
	}


func _find_files(root: String, extensions: Array) -> Array:
	var found: Array = []
	var pending: Array[String] = [root]
	while not pending.is_empty():
		var current: String = pending.pop_back()
		var dir := DirAccess.open(current)
		if dir == null:
			continue
		dir.list_dir_begin()
		var entry := dir.get_next()
		while entry != "":
			if dir.current_is_dir():
				if not entry.begins_with("."):
					pending.append(current.path_join(entry) + "/")
			else:
				for extension in extensions:
					if entry.ends_with(String(extension)):
						found.append(current.path_join(entry))
						break
			entry = dir.get_next()
		dir.list_dir_end()
	return found
