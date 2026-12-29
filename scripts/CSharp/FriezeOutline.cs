using System;
using System.Collections.Generic;
using Godot;

namespace UbiArt2Godot
{
	public enum CollisionMode { None, LevelDesign, All }

	/// <summary>
	/// UbiArt "friezes" are spline terrains: a polyline of control points plus a config that says which texture strip
	/// goes on which edge. The cooked scene only keeps the finished triangle mesh, so the spline itself is not stored.
	/// What can be recovered from that mesh is its boundary: the edges that belong to exactly one triangle, chained into
	/// closed loops. That loop is the outline of the terrain, and it is what Godot needs for a Path2D (editable curve)
	/// and for collision. Everything here works in the same local space as the Polygon2D points (pixels, y down).
	/// </summary>
	public static class FriezeOutline
	{
		public sealed class Loop
		{
			public Vector2[] Points = Array.Empty<Vector2>();
			public float Area;                       // signed; every triangle is wound the same way, so outer loops are > 0
			public bool IsHole => Area < 0f;
		}

		/// <param name="weld">Positions closer than this snap together. Seams of a frieze repeat vertices with other UVs.</param>
		/// <param name="flat">Points closer than this to the line through their neighbours are dropped (straight runs).</param>
		public static List<Loop> Extract(Vector2[] points, IReadOnlyList<int> indices, float weld = 0.05f, float flat = 0.05f)
		{
			var loops = new List<Loop>();
			if (points.Length == 0 || indices.Count < 3) return loops;

			// 1. weld vertices that share a position
			var ids = new Dictionary<(long, long), int>();
			var positions = new List<Vector2>();
			var map = new int[points.Length];

			for (int i = 0; i < points.Length; i++)
			{
				var key = ((long)MathF.Round(points[i].X / weld), (long)MathF.Round(points[i].Y / weld));
				if (!ids.TryGetValue(key, out int id))
				{
					id = positions.Count;
					ids[key] = id;
					positions.Add(points[i]);
				}
				map[i] = id;
			}

			// 2. directed edges of triangles wound one way; an edge and its reverse cancel, what is left is the boundary
			var edges = new Dictionary<(int, int), int>();

			void Add(int a, int b)
			{
				if (edges.TryGetValue((b, a), out int opposite))
				{
					if (opposite <= 1) edges.Remove((b, a)); else edges[(b, a)] = opposite - 1;
				}
				else
				{
					edges[(a, b)] = edges.TryGetValue((a, b), out int same) ? same + 1 : 1;
				}
			}

			for (int i = 0; i + 2 < indices.Count; i += 3)
			{
				int i0 = indices[i], i1 = indices[i + 1], i2 = indices[i + 2];
				if (i0 < 0 || i1 < 0 || i2 < 0 || i0 >= points.Length || i1 >= points.Length || i2 >= points.Length) continue;

				int a = map[i0], b = map[i1], c = map[i2];
				if (a == b || b == c || a == c) continue;

				float cross = (positions[b] - positions[a]).Cross(positions[c] - positions[a]);
				if (MathF.Abs(cross) < 1e-6f) continue;     // sliver: no area, would only create noise
				if (cross < 0f) (b, c) = (c, b);            // wind every triangle the same way

				Add(a, b); Add(b, c); Add(c, a);
			}

			// 3. chain the boundary edges into loops
			var outgoing = new Dictionary<int, List<int>>();
			foreach (var (source, target) in edges.Keys)
			{
				if (!outgoing.TryGetValue(source, out List<int>? list)) outgoing[source] = list = new List<int>();
				list.Add(target);
			}

			var used = new HashSet<(int, int)>();

			foreach ((int, int) start in new List<(int, int)>(edges.Keys))
			{
				if (used.Contains(start)) continue;

				var ring = new List<int> { start.Item1 };
				(int, int) edge = start;
				bool closed = false;

				while (true)
				{
					used.Add(edge);
					int to = edge.Item2;

					if (to == start.Item1) { closed = true; break; }

					ring.Add(to);

					int next = -1;
					if (outgoing.TryGetValue(to, out List<int>? candidates))
						foreach (int c in candidates)
							if (!used.Contains((to, c))) { next = c; break; }

					if (next < 0) break;   // open chain: a broken mesh, leave it out
					edge = (to, next);
				}

				if (!closed || ring.Count < 3) continue;

				List<Vector2> pts = Simplify(ring.ConvertAll(i => positions[i]), flat);
				if (pts.Count < 3) continue;

				loops.Add(new Loop { Points = pts.ToArray(), Area = SignedArea(pts) });
			}

			return loops;
		}

		static float SignedArea(List<Vector2> p)
		{
			float sum = 0f;
			for (int i = 0; i < p.Count; i++)
			{
				Vector2 a = p[i], b = p[(i + 1) % p.Count];
				sum += a.X * b.Y - b.X * a.Y;
			}
			return sum * 0.5f;
		}

		// drops points that lie on the straight line between their neighbours (a flat ground strip has hundreds)
		static List<Vector2> Simplify(List<Vector2> ring, float tolerance)
		{
			for (int pass = 0; pass < 4 && ring.Count > 3; pass++)
			{
				var kept = new List<Vector2>(ring.Count);
				int n = ring.Count;

				for (int i = 0; i < n; i++)
				{
					Vector2 prev = kept.Count > 0 ? kept[^1] : ring[(i + n - 1) % n];
					Vector2 cur = ring[i], next = ring[(i + 1) % n];
					if (DistanceToLine(cur, prev, next) >= tolerance) kept.Add(cur);
				}

				if (kept.Count < 3 || kept.Count == ring.Count) break;
				ring = kept;
			}

			return ring;
		}

		static float DistanceToLine(Vector2 p, Vector2 a, Vector2 b)
		{
			Vector2 d = b - a;
			float length = d.Length();
			if (length < 1e-6f) return float.MaxValue;   // a spike: keep it
			return MathF.Abs(d.Cross(p - a)) / length;
		}

		/// <summary>The real spline of an Origins / Jungle Run frieze: its stored control points, closed when the frieze is a loop.</summary>
		public static void AddSpline(Node2D parent, IReadOnlyList<(float X, float Y, float Scale)> points, float scale, bool loop)
		{
			var curve = new Curve2D();
			foreach (var p in points) curve.AddPoint(new Vector2(p.X * scale, -p.Y * scale));
			if (loop && points.Count > 2) curve.AddPoint(new Vector2(points[0].X * scale, -points[0].Y * scale));

			parent.AddChild(new Path2D { Name = "Spline", Curve = curve });
		}

		/// <summary>One closed Path2D per loop (editable in the editor; holes are named Hole_n).</summary>
		public static int AddPaths(Node2D parent, List<Loop> loops)
		{
			int outer = 0, holes = 0;

			foreach (Loop loop in loops)
			{
				var curve = new Curve2D();
				foreach (Vector2 p in loop.Points) curve.AddPoint(p);
				curve.AddPoint(loop.Points[0]);   // close the loop

				parent.AddChild(new Path2D { Name = loop.IsHole ? "Hole_" + holes++ : "Outline_" + outer++, Curve = curve });
			}

			return loops.Count;
		}

		/// <summary>A StaticBody2D with one CollisionPolygon2D per outer loop (Solids mode splits concave shapes). Null when there is none.
		/// Holes are skipped: filling them is wrong, and a collision strip rarely has any.</summary>
		public static StaticBody2D? BuildCollision(List<Loop> loops)
		{
			var body = new StaticBody2D { Name = "Collision" };
			int count = 0;

			foreach (Loop loop in loops)
			{
				if (loop.IsHole) continue;

				body.AddChild(new CollisionPolygon2D
				{
					Name = "Shape_" + count++,
					Polygon = loop.Points,
					BuildMode = CollisionPolygon2D.BuildModeEnum.Solids
				});
			}

			if (count == 0) { body.Free(); return null; }
			return body;
		}
	}
}
