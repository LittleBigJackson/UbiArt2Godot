namespace UbiArt2Godot
{
	/// <summary>
	/// The GDScript embedded in every converted frieze. It is built into the scene, so the scene works in any
	/// Godot 4 project without copying scripts around. Edit the "Spline" child and the frieze follows.
	/// </summary>
	public static class FriezeScript
	{
		public const string Source = """
@tool
extends Node2D
## UbiArt frieze: draws a texture strip (and optional fill) along the "Spline" Path2D child.

@export_group("Textures")
@export var edge_texture: Texture2D
@export var fill_texture: Texture2D
@export var use_caps := false
@export var body_region := Rect2(0, 0, 1, 1)
@export var start_region := Rect2(0.5, 0.5, 0.5, 0.5)
@export var end_region := Rect2(0, 0.5, 0.5, 0.5)
@export var flip_u := false
@export var flip_v := false

@export_group("Size (UbiArt units)")
@export var pixels_per_unit := 64.0
@export var strip_height := 1.0
@export var tile_length := 1.0
@export var fill_size := Vector2(4, 4)
@export var visual_offset := 0.0

@export_group("Shape")
@export var closed := false
@export_range(4.0, 128.0) var segment_pixels := 16.0

@export_group("Collision")
@export var collision_enabled := false
@export var collision_offset := 0.0

var _made: Array[Node] = []
var _last_key := 0


func _ready() -> void:
	set_process(Engine.is_editor_hint())
	rebuild()


func _process(_delta: float) -> void:
	if _key() != _last_key:
		rebuild()


func _key() -> int:
	var state := [edge_texture, fill_texture, use_caps, body_region, start_region, end_region, flip_u, flip_v,
		pixels_per_unit, strip_height, tile_length, fill_size, visual_offset, closed, segment_pixels,
		collision_enabled, collision_offset]
	var path := get_node_or_null("Spline") as Path2D
	if path and path.curve:
		state.append(path.transform)
		for i in path.curve.point_count:
			state.append(path.curve.get_point_position(i))
			state.append(path.curve.get_point_in(i))
			state.append(path.curve.get_point_out(i))
	return state.hash()


func rebuild() -> void:
	_last_key = _key()
	for node in _made:
		if is_instance_valid(node):
			remove_child(node)
			node.queue_free()
	_made.clear()

	var path := get_node_or_null("Spline") as Path2D
	if not path or not path.curve or path.curve.point_count < 2:
		return

	# work on a copy in this node's space, closed if asked
	var curve := Curve2D.new()
	var xf := path.transform
	for i in path.curve.point_count:
		curve.add_point(xf * path.curve.get_point_position(i),
			xf.basis_xform(path.curve.get_point_in(i)), xf.basis_xform(path.curve.get_point_out(i)))
	var last := curve.point_count - 1
	if closed and curve.get_point_position(0).distance_to(curve.get_point_position(last)) > 0.5:
		curve.add_point(curve.get_point_position(0), curve.get_point_in(0))

	var length := curve.get_baked_length()
	if length < 1.0:
		return

	# normals point "up" for a left-to-right line, outwards for a clockwise (on screen) outline
	var side := 1.0
	if closed:
		var outline := curve.get_baked_points()
		var area := 0.0
		for i in outline.size():
			area += outline[i].cross(outline[(i + 1) % outline.size()])
		if area < 0.0:
			side = -1.0
		if fill_texture:
			_add_fill(outline)

	_add_strip(curve, length, side)

	if collision_enabled:
		_add_collision(curve, length, side)


func _add(node: Node) -> void:
	add_child(node, false, Node.INTERNAL_MODE_FRONT)
	_made.append(node)


func _add_fill(outline: PackedVector2Array) -> void:
	var points := outline.duplicate()
	if points.size() > 1 and points[0].distance_to(points[points.size() - 1]) < 0.5:
		points.remove_at(points.size() - 1)
	var indices := Geometry2D.triangulate_polygon(points)
	if indices.is_empty():
		push_warning("Frieze fill: the outline crosses itself.")
		return

	var tile := fill_size * pixels_per_unit
	var tex := fill_texture.get_size()
	var uv := PackedVector2Array()
	for p in points:
		uv.append(p / tile * tex)
	var triangles: Array = []
	for i in range(0, indices.size(), 3):
		triangles.append(indices.slice(i, i + 3))

	var node := Polygon2D.new()
	node.texture = fill_texture
	node.texture_repeat = CanvasItem.TEXTURE_REPEAT_ENABLED
	node.polygon = points
	node.uv = uv
	node.polygons = triangles
	_add(node)


func _normal(curve: Curve2D, length: float, d: float, side: float) -> Vector2:
	var a := d - 2.0
	var b := d + 2.0
	if closed:
		a = fposmod(a, length)
		b = fposmod(b, length)
	else:
		a = clampf(a, 0.0, length)
		b = clampf(b, 0.0, length)
	var t := (curve.sample_baked(b) - curve.sample_baked(a)).normalized()
	return Vector2(t.y, -t.x) * side


func _add_strip(curve: Curve2D, length: float, side: float) -> void:
	var mesh := {"points": [], "uv": [], "triangles": []}
	var tile := maxf(tile_length * pixels_per_unit, 1.0)
	var from := 0.0
	var to := length

	if use_caps and not closed and edge_texture:
		var tex := edge_texture.get_size()
		var height := strip_height * pixels_per_unit
		var start_len := height * (start_region.size.x * tex.x) / maxf(start_region.size.y * tex.y, 1.0)
		var end_len := height * (end_region.size.x * tex.x) / maxf(end_region.size.y * tex.y, 1.0)
		var fit := minf(1.0, length / maxf(start_len + end_len, 1.0))
		from = start_len * fit
		to = length - end_len * fit
		_add_piece(mesh, curve, length, side, 0.0, from, start_region, 1.0)
		_add_piece(mesh, curve, length, side, to, length, end_region, 1.0)

	if closed:
		# whole number of repeats so the seam joins up
		tile = length / maxf(roundf(length / tile), 1.0)

	var at := from
	while at < to - 0.5:
		var next := minf(at + tile, to)
		_add_piece(mesh, curve, length, side, at, next, body_region, (next - at) / tile)
		at = next

	if mesh.points.is_empty():
		return
	var node := Polygon2D.new()
	node.texture = edge_texture
	if not edge_texture:
		node.color = Color(0.5, 0.5, 0.5, 0.8)
		mesh.uv = []
	node.polygon = PackedVector2Array(mesh.points)
	node.uv = PackedVector2Array(mesh.uv)
	node.polygons = mesh.triangles
	_add(node)


# one stretch of the line showing region.x .. region.x + region.w * fraction
func _add_piece(mesh: Dictionary, curve: Curve2D, length: float, side: float,
		from: float, to: float, region: Rect2, fraction: float) -> void:
	if to - from < 0.01:
		return
	var tex := edge_texture.get_size() if edge_texture else Vector2.ONE
	var inset := Vector2(0.5, 0.5) / tex    # keeps the neighbouring region from bleeding in
	var u0 := region.position.x + inset.x
	var u1 := region.end.x - inset.x
	var top_v := region.position.y + inset.y
	var bottom_v := region.end.y - inset.y
	if flip_v:
		var swap := top_v
		top_v = bottom_v
		bottom_v = swap

	var half := strip_height * pixels_per_unit * 0.5
	var shift := visual_offset * pixels_per_unit
	var steps := maxi(1, ceili((to - from) / segment_pixels))
	var first: int = mesh.points.size()

	for i in steps + 1:
		var k := float(i) / steps
		var d := lerpf(from, to, k)
		var p := curve.sample_baked(d)
		var n := _normal(curve, length, d, side)
		var u := lerpf(u0, u1, k * fraction)
		if flip_u:
			u = u0 + u1 - u
		mesh.points.append(p + n * (half + shift))
		mesh.points.append(p - n * (half - shift))
		mesh.uv.append(Vector2(u, top_v) * tex)
		mesh.uv.append(Vector2(u, bottom_v) * tex)
		if i > 0:
			var v := first + i * 2
			mesh.triangles.append(PackedInt32Array([v - 2, v, v - 1]))
			mesh.triangles.append(PackedInt32Array([v - 1, v, v + 1]))


func _add_collision(curve: Curve2D, length: float, side: float) -> void:
	var steps := maxi(1, ceili(length / segment_pixels))
	var line := PackedVector2Array()
	for i in steps + 1:
		var d := length * i / steps
		line.append(curve.sample_baked(d) + _normal(curve, length, d, side) * collision_offset * pixels_per_unit)

	var body := StaticBody2D.new()
	for i in steps:
		var segment := SegmentShape2D.new()
		segment.a = line[i]
		segment.b = line[i + 1]
		var shape := CollisionShape2D.new()
		shape.shape = segment
		body.add_child(shape)
	_add(body)
""";
	}
}
