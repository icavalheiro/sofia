@tool
extends RefCounted

# Editor operations exposed by the Sofia bridge. Every function runs on the editor's main thread (called from the
# plugin's _process) and mutates the edited scene through EditorUndoRedoManager, so the user can undo anything the
# agent did with Ctrl+Z.

const MAX_TREE_NODES := 2000
const MAX_PROPERTIES := 64


# --- entry point ------------------------------------------------------------


func handle(op: String, params: Dictionary) -> Dictionary:
	match op:
		"ping":
			return _ok({"pong": true, "engine": Engine.get_version_info()["string"]})
		"editor.status":
			return _status()
		"scene.open":
			return _scene_open(params)
		"scene.tree":
			return _scene_tree(params)
		"scene.node":
			return _scene_node(params)
		"scene.save":
			return _scene_save(params)
		"scene.reload":
			return _scene_reload(params)
		"scene.close":
			return _scene_close()
		"node.create":
			return _node_create(params)
		"node.set":
			return _node_set(params)
		"node.delete":
			return _node_delete(params)
		"node.duplicate":
			return _node_duplicate(params)
		"node.select":
			return _node_select(params)
		"play":
			return _play(params)
		"play.stop":
			return _play_stop()
		_:
			return _fail("unknown_op", "Unknown editor operation '%s'." % op)


func _ok(result: Variant) -> Dictionary:
	return {"ok": true, "result": result}


func _fail(code: String, message: String) -> Dictionary:
	return {"ok": false, "error": {"code": code, "message": message}}


# --- scene state ------------------------------------------------------------


func _edited_root() -> Node:
	return EditorInterface.get_edited_scene_root()


func _require_root() -> Dictionary:
	var root := _edited_root()
	if root == null:
		return _fail("no_scene", "No scene is open in the Godot editor. Open one (scene.open) or use the headless `godot` tool on scene files.")
	return _ok(root)


func _status() -> Dictionary:
	var root := _edited_root()
	var path := ""
	if root != null:
		path = String(root.scene_file_path)
	var open_scenes: Array = []
	for scene in EditorInterface.get_open_scenes():
		open_scenes.append(String(scene))
	var unsaved: Array = []
	for scene in EditorInterface.get_unsaved_scenes():
		unsaved.append(String(scene))
	var selection: Array = []
	for node in EditorInterface.get_selection().get_selected_nodes():
		selection.append(_relative_path(root, node))
	return _ok({
		"project": ProjectSettings.globalize_path("res://"),
		"engine": Engine.get_version_info()["string"],
		"edited_scene": path,
		"scene_name": "" if root == null else String(root.name),
		"dirty": unsaved.has(path),
		"open_scenes": open_scenes,
		"unsaved_scenes": unsaved,
		"selection": selection,
		"playing": EditorInterface.is_playing_scene(),
		"playing_scene": String(EditorInterface.get_playing_scene()),
	})


func _scene_open(params: Dictionary) -> Dictionary:
	var path := String(params.get("path", "")).strip_edges()
	if path.is_empty():
		return _fail("bad_request", "scene.open needs the scene path (e.g. res://levels/level_1.tscn).")
	if not path.begins_with("res://"):
		path = "res://" + path.trim_prefix("/")
	if not FileAccess.file_exists(path):
		return _fail("not_found", "Scene file does not exist: " + path)
	EditorInterface.open_scene_from_path(path)
	var root := _edited_root()
	return _ok({
		"opened": path,
		"edited_scene": "" if root == null else String(root.scene_file_path),
	})


func _scene_tree(params: Dictionary) -> Dictionary:
	var check := _require_root()
	if check.get("ok") != true:
		return check
	var root: Node = check["result"]
	var depth := int(params.get("depth", 6))
	var budget := {"count": 0, "max": int(params.get("max_nodes", MAX_TREE_NODES))}
	var with_properties := bool(params.get("properties", false))
	var tree := _dump_node(root, root, 0, depth, budget, with_properties)
	return _ok({
		"scene": String(root.scene_file_path),
		"nodes": int(budget["count"]),
		"root": tree,
	})


func _scene_node(params: Dictionary) -> Dictionary:
	var check := _require_root()
	if check.get("ok") != true:
		return check
	var root: Node = check["result"]
	var node := _resolve_node(root, String(params.get("path", "root")))
	if node == null:
		return _fail("not_found", "Node not found: " + String(params.get("path", "")))
	var out := _dump_node(root, node, 0, 1, {"count": 0, "max": 1}, bool(params.get("properties", true)))
	out.erase("children")
	return _ok(out)


func _scene_save(params: Dictionary) -> Dictionary:
	var check := _require_root()
	if check.get("ok") != true:
		return check
	var root: Node = check["result"]
	var current := String(root.scene_file_path)
	var target := String(params.get("path", "")).strip_edges()
	if not target.is_empty() and not target.begins_with("res://"):
		target = "res://" + target.trim_prefix("/")

	if current.is_empty():
		if target.is_empty():
			return _fail("scene_unsaved", "This scene has never been saved; pass `path` (e.g. res://levels/new.tscn) to save it.")
		_make_dir(target)
		EditorInterface.save_scene_as(target)
		return _ok({"saved": target, "scene": target, "absolute_path": ProjectSettings.globalize_path(target)})

	if not target.is_empty() and target != current:
		_make_dir(target)
		EditorInterface.save_scene_as(target)
		return _ok({"saved": target, "scene": target, "absolute_path": ProjectSettings.globalize_path(target)})

	var error := EditorInterface.save_scene()
	if error != OK:
		return _fail("save_failed", "The editor could not save %s (error %d)." % [current, error])
	return _ok({"saved": current, "scene": current, "absolute_path": ProjectSettings.globalize_path(current)})


func _scene_reload(params: Dictionary) -> Dictionary:
	var root := _edited_root()
	if root == null:
		return _fail("no_scene", "No scene is open in the Godot editor.")
	var path := String(params.get("path", ""))
	if path.is_empty():
		path = String(root.scene_file_path)
	if path.is_empty():
		return _fail("scene_unsaved", "The scene has never been saved, so there is nothing to reload.")
	EditorInterface.reload_scene_from_path(path)
	return _ok({"reloaded": path})


func _scene_close() -> Dictionary:
	var root := _edited_root()
	var path := "" if root == null else String(root.scene_file_path)
	var error := EditorInterface.close_scene()
	if error != OK:
		return _fail("close_failed", "The editor could not close the scene (error %d)." % error)
	return _ok({"closed": path})


# --- live editing -----------------------------------------------------------


func _node_create(params: Dictionary) -> Dictionary:
	var check := _require_root()
	if check.get("ok") != true:
		return check
	var root: Node = check["result"]
	var parent := _resolve_node(root, String(params.get("parent", "root")))
	if parent == null:
		return _fail("not_found", "Parent node not found: " + String(params.get("parent", "")))
	var type_name := String(params.get("type", "")).strip_edges()
	if type_name.is_empty():
		return _fail("bad_request", "node.create needs `type` (a built-in class or a project class_name).")
	var node := _instantiate_class(type_name)
	if node == null:
		return _fail("unknown_class", "Unknown or non-instantiable type '%s'. Pass a built-in class (e.g. Sprite2D, Area2D) or a project class_name." % type_name)

	var wanted := String(params.get("name", type_name))
	var properties = params.get("properties", {})
	var warnings: Array = []
	if typeof(properties) == TYPE_DICTIONARY and not properties.is_empty():
		warnings = _apply_properties(node, properties)
	node.name = wanted

	var undo = _undo_redo()
	if undo == null:
		parent.add_child(node, true)
		node.owner = root
	else:
		undo.create_action("Sofia: add " + wanted, UndoRedo.MERGE_DISABLE, root)
		undo.add_do_method(parent, "add_child", node, true)
		undo.add_do_method(node, "set_owner", root)
		undo.add_do_reference(node)
		undo.add_undo_method(parent, "remove_child", node)
		undo.commit_action()

	for child in node.find_children("*", "", true, false):
		child.owner = root
	var result := {
		"node_path": _relative_path(root, node),
		"name": String(node.name),
		"type": node.get_class(),
		"parent": _relative_path(root, parent),
		"warnings": warnings,
	}
	EditorInterface.edit_node(node)
	return _ok(result)


func _node_set(params: Dictionary) -> Dictionary:
	var check := _require_root()
	if check.get("ok") != true:
		return check
	var root: Node = check["result"]
	var node := _resolve_node(root, String(params.get("path", "root")))
	if node == null:
		return _fail("not_found", "Node not found: " + String(params.get("path", "")))
	var properties = params.get("properties", {})
	if typeof(properties) != TYPE_DICTIONARY or properties.is_empty():
		return _fail("bad_request", "node.set needs a non-empty `properties` object.")

	var warnings: Array = []
	var applied: Array = []
	for key in properties.keys():
		var property := String(key)
		var raw = properties[key]

		if property == "script":
			var script = _decode_value(raw)
			if not (script is Script):
				warnings.append("script: expected a Script resource path (e.g. res://player.gd)")
				continue
			_set_script(node, script, root)
			applied.append("script")
			continue

		var info := _property_info(node, property)
		if info.is_empty():
			warnings.append("%s: this node has no such property" % property)
			continue
		var expected := int(info.get("type", TYPE_NIL))
		var previous = node.get(property)
		var value = _coerce_enum(_decode_value(raw), info)
		if expected == TYPE_OBJECT and typeof(value) == TYPE_STRING:
			var resource = _instantiate_resource(String(value))
			if resource == null:
				warnings.append("%s: unknown resource class (pass a res:// path or a built-in resource class name)" % property)
				continue
			value = resource
		_set_property(node, property, value, previous, root)
		if expected != TYPE_NIL and typeof(node.get(property)) != expected:
			warnings.append("%s: value not applied (expected %s)" % [property, type_string(expected)])
		else:
			applied.append(property)
	return _ok({"node": _relative_path(root, node), "applied": applied, "warnings": warnings})


func _node_delete(params: Dictionary) -> Dictionary:
	var check := _require_root()
	if check.get("ok") != true:
		return check
	var root: Node = check["result"]
	var node := _resolve_node(root, String(params.get("path", "root")))
	if node == null:
		return _fail("not_found", "Node not found: " + String(params.get("path", "")))
	if node == root:
		return _fail("bad_request", "Refusing to delete the scene root.")
	var parent := node.get_parent()
	if parent == null:
		return _fail("bad_request", "Node has no parent: " + String(params.get("path", "")))
	var path := _relative_path(root, node)
	var undo = _undo_redo()
	if undo == null:
		parent.remove_child(node)
	else:
		undo.create_action("Sofia: delete " + path, UndoRedo.MERGE_DISABLE, root)
		undo.add_do_method(parent, "remove_child", node)
		undo.add_undo_method(parent, "add_child", node, true)
		undo.add_undo_method(node, "set_owner", root)
		undo.add_undo_reference(node)
		undo.commit_action()
	return _ok({"deleted": path})


func _node_duplicate(params: Dictionary) -> Dictionary:
	var check := _require_root()
	if check.get("ok") != true:
		return check
	var root: Node = check["result"]
	var node := _resolve_node(root, String(params.get("path", "")))
	if node == null:
		return _fail("not_found", "Node not found: " + String(params.get("path", "")))
	var parent := node.get_parent()
	if parent == null:
		return _fail("bad_request", "The scene root cannot be duplicated.")
	var copy := node.duplicate() as Node
	if copy == null:
		return _fail("duplicate_failed", "Could not duplicate " + String(node.name))
	copy.name = String(params.get("name", String(node.name) + "Copy"))
	var undo = _undo_redo()
	if undo == null:
		parent.add_child(copy, true)
		copy.owner = root
	else:
		undo.create_action("Sofia: duplicate " + String(node.name), UndoRedo.MERGE_DISABLE, root)
		undo.add_do_method(parent, "add_child", copy, true)
		undo.add_do_method(copy, "set_owner", root)
		undo.add_do_reference(copy)
		undo.add_undo_method(parent, "remove_child", copy)
		undo.commit_action()
	for child in copy.find_children("*", "", true, false):
		child.owner = root
	return _ok({"node_path": _relative_path(root, copy), "name": String(copy.name), "source": _relative_path(root, node)})


func _node_select(params: Dictionary) -> Dictionary:
	var check := _require_root()
	if check.get("ok") != true:
		return check
	var root: Node = check["result"]
	var node := _resolve_node(root, String(params.get("path", "root")))
	if node == null:
		return _fail("not_found", "Node not found: " + String(params.get("path", "")))
	var selection := EditorInterface.get_selection()
	selection.clear()
	selection.add_node(node)
	EditorInterface.edit_node(node)
	return _ok({"selected": _relative_path(root, node), "type": node.get_class()})


func _play(params: Dictionary) -> Dictionary:
	var mode := String(params.get("mode", "current"))
	match mode:
		"main":
			EditorInterface.play_main_scene()
		"current":
			EditorInterface.play_current_scene()
		"scene":
			var path := String(params.get("path", ""))
			if path.is_empty():
				return _fail("bad_request", "play with mode 'scene' needs `path`.")
			if not path.begins_with("res://"):
				path = "res://" + path.trim_prefix("/")
			if not FileAccess.file_exists(path):
				return _fail("not_found", "Scene file does not exist: " + path)
			EditorInterface.play_custom_scene(path)
		_:
			return _fail("bad_request", "Unknown play mode '%s' (use main, current or scene)." % mode)
	return _ok({"playing": true, "mode": mode, "scene": String(EditorInterface.get_playing_scene())})


func _play_stop() -> Dictionary:
	EditorInterface.stop_playing_scene()
	return _ok({"playing": false})


# --- undoable mutations -----------------------------------------------------


func _undo_redo():
	if EditorInterface.has_method("get_editor_undo_redo"):
		return EditorInterface.get_editor_undo_redo()
	return null


func _set_property(node: Object, property: String, value: Variant, previous: Variant, context: Object) -> void:
	var undo = _undo_redo()
	if undo == null:
		node.set(property, value)
		return
	undo.create_action("Sofia: set %s" % property, UndoRedo.MERGE_DISABLE, context)
	undo.add_do_property(node, property, value)
	undo.add_undo_property(node, property, previous)
	undo.commit_action()


func _set_script(node: Object, script: Script, context: Object) -> void:
	var previous = node.get_script()
	var undo = _undo_redo()
	if undo == null:
		node.set_script(script)
		return
	undo.create_action("Sofia: set script", UndoRedo.MERGE_DISABLE, context)
	undo.add_do_method(node, "set_script", script)
	undo.add_undo_method(node, "set_script", previous)
	undo.commit_action()


# --- node helpers -----------------------------------------------------------


func _resolve_node(root: Node, raw_path: String) -> Node:
	if root == null:
		return null
	var path := raw_path.strip_edges()
	if path.is_empty() or path == "." or path == "root":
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
	if root == null or node == null:
		return ""
	var parts: Array[String] = []
	var current := node
	while current != null and current != root:
		parts.push_front(String(current.name))
		current = current.get_parent()
	if current == null:
		return String(node.get_path())
	return "/".join(parts)


func _instantiate_class(type_name: String) -> Node:
	if type_name.is_empty():
		return null
	if ClassDB.class_exists(type_name):
		if not ClassDB.can_instantiate(type_name):
			return null
		return ClassDB.instantiate(type_name) as Node
	for entry in ProjectSettings.get_global_class_list():
		if String(entry.get("class", "")) == type_name:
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


func _property_info(node: Object, property: String) -> Dictionary:
	for entry in node.get_property_list():
		if String(entry.get("name", "")) == property:
			return entry
	return {}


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
	if script != null and String(script.resource_path) != "":
		out["script"] = String(script.resource_path)
	if with_properties:
		out["properties"] = _dump_properties(node)
	if depth < max_depth:
		for child in node.get_children():
			if int(budget["count"]) >= int(budget["max"]):
				out["truncated"] = true
				break
			out["children"].append(_dump_node(root, child, depth + 1, max_depth, budget, with_properties))
	return out


func _dump_properties(node: Node) -> Dictionary:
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
		if count >= MAX_PROPERTIES:
			break
		output[property] = _variant_to_text(node.get(property))
		count += 1
	return output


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


# --- typed property values --------------------------------------------------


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
		var valid := c == "_" or (c >= "A" and c <= "Z") or (c >= "a" and c <= "z") or (i > 0 and c >= "0" and c <= "9")
		if not valid:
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
			if options[i].strip_edges().split(":")[0].strip_edges() == wanted:
				return i
	return value


func _apply_properties(node: Node, properties: Dictionary) -> Array:
	var warnings: Array = []
	for key in properties.keys():
		var property := String(key)
		var raw = properties[key]

		if property == "script":
			var script = _decode_value(raw)
			if script is Script:
				node.set_script(script)
			else:
				warnings.append("script: expected a Script resource path (e.g. res://player.gd)")
			continue

		var info := _property_info(node, property)
		if info.is_empty():
			warnings.append("%s: this node has no such property" % property)
			continue
		var expected := int(info.get("type", TYPE_NIL))
		var value = _coerce_enum(_decode_value(raw), info)
		if expected == TYPE_OBJECT and typeof(value) == TYPE_STRING:
			var resource = _instantiate_resource(String(value))
			if resource == null:
				warnings.append("%s: unknown resource class (pass a res:// path or a built-in resource class name)" % property)
				continue
			value = resource
		node.set(property, value)
		if expected != TYPE_NIL and typeof(node.get(property)) != expected:
			warnings.append("%s: value not applied (expected %s)" % [property, type_string(expected)])
	return warnings


func _make_dir(res_path: String) -> void:
	var dir := res_path.get_base_dir()
	if dir.is_empty() or dir == "res://":
		return
	var absolute := ProjectSettings.globalize_path(dir)
	if not DirAccess.dir_exists_absolute(absolute):
		DirAccess.make_dir_recursive_absolute(absolute)
