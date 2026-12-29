using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Godot;

namespace UbiArt2Godot
{
	public sealed class BuildOptions
	{
		public float ZScale = 100f;            // UbiArt Z -> z_index multiplier
		public bool LinearInterpolation = true;
		public float PositionEpsilon = 0.01f;  // pixels; vertex changes below this are not keyed
		public bool ExportSkeleton = true;     // add a Skeleton2D with one Bone2D per skeleton bone
		public bool AnimateSkeleton = true;    // key the bones in every animation (the polygons are not skinned to them)
		// For actors placed in a level: no z_index per patch, only tree order (back to front), so the whole actor sits at
		// one depth and friezes cannot slip between its parts. Depth swaps during an animation are not kept.
		public bool FlatDepth = false;
	}

	/// <summary>
	/// Turns a <see cref="BakedActor"/> into a Node2D tree: one Polygon2D per patch (49 vertices, 72 triangles,
	/// pixel UVs on the atlas) and an AnimationPlayer with one animation per ANM. Vertices, visibility, z_index
	/// and alpha are baked per frame, so the result matches the poser exactly.
	/// </summary>
	public static class SceneBuilder
	{
		const int Grid = 6;

		/// <summary>A copy of a texture that is stored losslessly compressed inside a saved scene, instead of as raw RGBA.</summary>
		public static Texture2D Compact(Texture2D texture)
		{
			Image image = texture.GetImage();
			if (image.IsCompressed()) image.Decompress();

			// KeepCompressedBuffer must be set first, or a running game drops the data the saver needs
			var copy = new PortableCompressedTexture2D { KeepCompressedBuffer = true };
			copy.CreateFromImage(image, PortableCompressedTexture2D.CompressionMode.Lossless);
			return copy;
		}

		public static Node2D Build(BakedActor actor, BuildOptions options)
		{
			var root = new Node2D { Name = ActorSource.Sanitize(actor.Name) };
			var nodes = new Dictionary<int, Polygon2D>();
			var polygons = BuildTriangles();
			List<Texture2D> atlases = actor.Atlases.Select(a => Compact(a.Texture)).ToList();

			// flat depth: tree order is the draw order, taken from the first frame of the default animation
			IEnumerable<BakedPatch> ordered = actor.Patches;
			BakedAnim? rest = actor.Anims.FirstOrDefault(a => a.Name == actor.DefaultAnimation && a.Ok);
			if (options.FlatDepth && rest != null)
				ordered = actor.Patches.OrderBy(p => rest.Series.TryGetValue(p.Id, out var r) ? r.FirstOrDefault(x => x != null)?.Z ?? p.FirstZ : p.FirstZ);

			foreach (BakedPatch patch in ordered)
			{
				Texture2D texture = atlases[patch.Atlas];
				Vector2 size = texture.GetSize();

				var node = new Polygon2D
				{
					Name = patch.Name,
					Texture = texture,
					UV = patch.Uv.Select(u => new Vector2(u.X * size.X, u.Y * size.Y)).ToArray(),
					Polygons = polygons.Duplicate(),
					Visible = false
				};

				// the first drawn sample of the first animation is the editor-time pose
				foreach (BakedAnim anim in actor.Anims)
				{
					PatchSample? first = anim.Series.TryGetValue(patch.Id, out var s) ? s.FirstOrDefault(x => x != null) : null;
					if (first == null) continue;
					node.Polygon = first.Pos;
					node.ZIndex = options.FlatDepth ? 0 : ToZ(first.Z, options);
					node.Visible = true;
					break;
				}

				root.AddChild(node);
				nodes[patch.Id] = node;
			}

			Dictionary<int, string>? bonePaths = options.ExportSkeleton && actor.Skeleton.Count > 0 ? AddSkeleton(root, actor.Skeleton) : null;
			HashSet<int>? animatedBones = bonePaths != null && options.AnimateSkeleton ? FindAnimatedBones(actor) : null;

			var library = new AnimationLibrary();
			foreach (BakedAnim baked in actor.Anims.Where(a => a.Ok))
				library.AddAnimation(baked.Name, BuildAnimation(actor, baked, options, bonePaths, animatedBones));

			var player = new AnimationPlayer { Name = "AnimationPlayer" };
			root.AddChild(player);
			player.AddAnimationLibrary("", library);

			if (actor.DefaultAnimation.Length > 0 && library.HasAnimation(actor.DefaultAnimation))
				player.Autoplay = actor.DefaultAnimation;

			return root;
		}

		static Animation BuildAnimation(BakedActor actor, BakedAnim baked, BuildOptions o, Dictionary<int, string>? bonePaths, HashSet<int>? animatedBones)
		{
			float fps = Math.Max(1f, actor.Options.Fps);
			var interp = o.LinearInterpolation ? Animation.InterpolationType.Linear : Animation.InterpolationType.Nearest;

			var animation = new Animation
			{
				ResourceName = baked.Name,
				Length = Math.Max(baked.LengthFrames / fps, 1f / fps),
				LoopMode = Animation.LoopModeEnum.Linear,
				Step = 1f / fps
			};

			float[] times = baked.Frames.Select(f => f / fps).ToArray();

			foreach (BakedPatch patch in actor.Patches)
			{
				string node = patch.Name;
				PatchSample?[]? series = baked.Series.TryGetValue(patch.Id, out var s) ? s : null;

				// visibility: keyed on change only
				var vt = new List<float>(); var vv = new List<bool>();
				for (int i = 0; i < times.Length; i++)
				{
					bool visible = series?[i] != null;
					if (vv.Count == 0 || vv[^1] != visible) { vt.Add(times[i]); vv.Add(visible); }
				}

				int track = AddTrack(animation, node + ":visible", Animation.UpdateMode.Discrete, Animation.InterpolationType.Nearest);
				for (int k = 0; k < vt.Count; k++) animation.TrackInsertKey(track, vt[k], vv[k]);

				if (series == null) continue;   // never drawn in this animation: the hidden key is all it needs

				// z_index: keyed on change only
				int lastZ = int.MinValue;
				if (!o.FlatDepth) track = AddTrack(animation, node + ":z_index", Animation.UpdateMode.Discrete, Animation.InterpolationType.Nearest);
				for (int i = 0; i < times.Length && !o.FlatDepth; i++)
				{
					if (series[i] == null) continue;
					int z = ToZ(series[i]!.Z, o);
					if (z != lastZ) { animation.TrackInsertKey(track, times[i], z); lastZ = z; }
				}

				// vertices: each run of consecutive drawn frames keeps the keys where the shape changes, plus the
				// frame before a change so linear interpolation does not smear across a held pose
				track = AddTrack(animation, node + ":polygon", Animation.UpdateMode.Continuous, interp);
				AddLinearKeys(animation, track, times, series,
					(a, b) => SameShape(a.Pos, b.Pos, o.PositionEpsilon),
					p => Variant.From(p.Pos));

				// alpha: a patch that fades in any animation gets the track in all of them, otherwise switching
				// animations would keep the last modulate
				if (patch.Fades)
				{
					track = AddTrack(animation, node + ":modulate", Animation.UpdateMode.Continuous, interp);
					AddLinearKeys(animation, track, times, series,
						(a, b) => Math.Abs(a.Alpha - b.Alpha) < 0.002f,
						p => Variant.From(new Color(1, 1, 1, p.Alpha)));
				}
			}

			if (bonePaths != null && animatedBones != null && baked.BoneFrames != null)
				AddBoneTracks(animation, actor, baked, times, bonePaths, animatedBones, interp);

			return animation;
		}

		// ---- skeleton

		/// <summary>Skeleton2D with one Bone2D per skeleton bone, nested like the skeleton. Returns each bone's path under the root.</summary>
		static Dictionary<int, string> AddSkeleton(Node2D root, List<BakedBone> bones)
		{
			var skeleton = new Skeleton2D { Name = "Skeleton2D" };
			root.AddChild(skeleton);

			var nodes = new Bone2D[bones.Count];

			for (int i = 0; i < bones.Count; i++)
			{
				BakedBone bone = bones[i];
				var node = new Bone2D { Name = bone.Name };
				node.Transform = bone.Rest;
				node.Rest = bone.Rest;

				// Always take control of length and angle. With auto-calculate on, a leaf bone (no Bone2D child) makes Godot
				// warn "No Bone2D children of node ..." when it enters the tree. A zero length is fine for a leaf.
				node.SetAutocalculateLengthAndAngle(false);
				node.SetLength(Math.Max(bone.Length, 0f));
				node.SetBoneAngle(0f);

				nodes[i] = node;
			}

			var paths = new Dictionary<int, string>();

			string PathOf(int i)
			{
				if (paths.TryGetValue(i, out string? known)) return known;
				int parent = bones[i].Parent;
				string path = (parent >= 0 ? PathOf(parent) : "Skeleton2D") + "/" + bones[i].Name;
				paths[i] = path;
				return path;
			}

			for (int i = 0; i < bones.Count; i++)
			{
				int parent = bones[i].Parent;
				if (parent >= 0) nodes[parent].AddChild(nodes[i]); else skeleton.AddChild(nodes[i]);
				PathOf(i);
			}

			return paths;
		}

		static bool SameLocal(Transform2D a, Transform2D b) =>
			a.Origin.DistanceTo(b.Origin) < 0.01f &&
			a.X.DistanceTo(b.X) < 1e-4f && a.Y.DistanceTo(b.Y) < 1e-4f;

		/// <summary>Bones that move in at least one animation. They get tracks in all animations, otherwise switching
		/// animations would keep the last pose of the previous one.</summary>
		static HashSet<int> FindAnimatedBones(BakedActor actor)
		{
			var moving = new HashSet<int>();

			foreach (BakedAnim anim in actor.Anims.Where(a => a.Ok && a.BoneFrames != null))
				foreach (Transform2D[]? frame in anim.BoneFrames!)
				{
					if (frame == null) continue;
					for (int i = 0; i < frame.Length && i < actor.Skeleton.Count; i++)
						if (!SameLocal(frame[i], actor.Skeleton[i].Rest)) moving.Add(i);
				}

			return moving;
		}

		static void AddBoneTracks(Animation animation, BakedActor actor, BakedAnim baked, float[] times,
			Dictionary<int, string> bonePaths, HashSet<int> animatedBones, Animation.InterpolationType interp)
		{
			Transform2D[]?[] frames = baked.BoneFrames!;
			int count = times.Length;

			foreach (int bone in animatedBones.OrderBy(i => i))
			{
				Transform2D rest = actor.Skeleton[bone].Rest;
				var pos = new Vector2[count]; var rot = new float[count]; var scl = new Vector2[count]; var skew = new float[count];
				float previous = 0f;

				for (int i = 0; i < count; i++)
				{
					Transform2D t = frames[i] != null && bone < frames[i]!.Length ? frames[i]![bone] : rest;
					pos[i] = t.Origin;
					scl[i] = t.Scale;
					skew[i] = t.Skew;

					// keep the angle continuous so linear interpolation never spins the long way round
					float r = t.Rotation;
					if (i > 0)
					{
						while (r - previous > Mathf.Pi) r -= Mathf.Tau;
						while (previous - r > Mathf.Pi) r += Mathf.Tau;
					}
					rot[i] = previous = r;
				}

				string path = bonePaths[bone];
				AddValueKeys(animation, path + ":position", times, pos, (a, b) => a.DistanceTo(b) < 0.01f, interp, v => Variant.From(v));
				AddValueKeys(animation, path + ":rotation", times, rot, (a, b) => Math.Abs(a - b) < 1e-4f, interp, v => Variant.From(v));
				AddValueKeys(animation, path + ":scale", times, scl, (a, b) => a.DistanceTo(b) < 1e-4f, interp, v => Variant.From(v));
				AddValueKeys(animation, path + ":skew", times, skew, (a, b) => Math.Abs(a - b) < 1e-4f, interp, v => Variant.From(v));
			}
		}

		/// <summary>Keys the first and last frame, and every frame where the value changes (plus the one before it).</summary>
		static void AddValueKeys<T>(Animation animation, string path, float[] times, T[] values, Func<T, T, bool> same,
			Animation.InterpolationType interp, Func<T, Variant> toVariant)
		{
			int track = AddTrack(animation, path, Animation.UpdateMode.Continuous, interp);

			for (int i = 0; i < values.Length; i++)
			{
				bool key = i == 0 || i == values.Length - 1 || !same(values[i - 1], values[i]) || !same(values[i], values[i + 1]);
				if (key) animation.TrackInsertKey(track, times[i], toVariant(values[i]));
			}
		}

		static void AddLinearKeys(
			Animation animation, int track, float[] times, PatchSample?[] series,
			Func<PatchSample, PatchSample, bool> same, Func<PatchSample, Variant> value)
		{
			int i = 0;

			while (i < series.Length)
			{
				if (series[i] == null) { i++; continue; }

				int runStart = i;
				int runEnd = i;
				while (runEnd + 1 < series.Length && series[runEnd + 1] != null) runEnd++;

				for (int k = runStart; k <= runEnd; k++)
				{
					bool changesFromPrev = k > runStart && !same(series[k - 1]!, series[k]!);
					bool changesToNext = k < runEnd && !same(series[k]!, series[k + 1]!);
					bool key = k == runStart || k == runEnd || changesFromPrev || changesToNext;
					if (key) animation.TrackInsertKey(track, times[k], value(series[k]!));
				}

				i = runEnd + 1;
			}
		}

		static int AddTrack(Animation animation, string path, Animation.UpdateMode update, Animation.InterpolationType interp)
		{
			int track = animation.AddTrack(Animation.TrackType.Value);
			animation.TrackSetPath(track, path);
			animation.TrackSetInterpolationType(track, interp);
			animation.ValueTrackSetUpdateMode(track, update);
			return track;
		}

		static bool SameShape(Vector2[] a, Vector2[] b, float eps)
		{
			for (int i = 0; i < a.Length; i++)
				if (Math.Abs(a[i].X - b[i].X) > eps || Math.Abs(a[i].Y - b[i].Y) > eps) return false;
			return true;
		}

		static int ToZ(float z, BuildOptions o) => Math.Clamp((int)MathF.Round(z * o.ZScale), -4096, 4096);

		static Godot.Collections.Array BuildTriangles()
		{
			var triangles = new Godot.Collections.Array();
			int w = Grid + 1;

			for (int y = 0; y < Grid; y++)
				for (int x = 0; x < Grid; x++)
				{
					int p0 = y * w + x, p1 = p0 + 1, p2 = p0 + w, p3 = p2 + 1;
					triangles.Add(new[] { p0, p2, p1 });
					triangles.Add(new[] { p1, p2, p3 });
				}

			return triangles;
		}

		// ---- output

		// nested nodes (the Bone2D hierarchy) must be owned by the root as well, or they are left out of the scene
		static void SetOwnerRecursive(Node node, Node owner)
		{
			foreach (Node child in node.GetChildren())
			{
				child.Owner = owner;
				SetOwnerRecursive(child, owner);
			}
		}

		/// <summary>Writes the scene (.scn binary or .tscn text; textures are embedded), optional atlas PNGs and a report.</summary>
		public static string Save(BakedActor actor, BuildOptions build, string folder, bool text, bool exportPngs)
		{
			string name = ActorSource.Sanitize(actor.Name);
			string dir = Path.Combine(folder, name);
			Directory.CreateDirectory(dir);

			Node2D root = Build(actor, build);

			// every node must be owned by the root to be packed
			SetOwnerRecursive(root, root);

			var packed = new PackedScene();
			Error error = packed.Pack(root);
			root.Free();

			if (error != Error.Ok) throw new IOException("PackedScene.Pack failed: " + error);

			string scenePath = Path.Combine(dir, name + (text ? ".tscn" : ".scn"));

			// Save to a temp folder first, then move the finished file into place. Writing straight into a
			// res:// folder lets the editor's filesystem scan (or OneDrive / antivirus) grab a half-written
			// file, which makes the save fail with CantCreate and leaves a truncated, corrupt .scn behind.
			string tempDir = Path.Combine(Path.GetTempPath(), "ubiart2godot_" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(tempDir);
			string tempScene = Path.Combine(tempDir, Path.GetFileName(scenePath));

			try
			{
				// Embedded atlases are raw RGBA, so compress the binary scene (the flag is ignored for .tscn).
				error = ResourceSaver.Save(packed, tempScene.Replace('\\', '/'),
					text ? ResourceSaver.SaverFlags.None : ResourceSaver.SaverFlags.Compress);
				if (error != Error.Ok) throw new IOException("Saving " + tempScene + " failed: " + error);

				for (int attempt = 0; ; attempt++)
				{
					try { File.Move(tempScene, scenePath, true); break; }
					catch (IOException) when (attempt < 4) { System.Threading.Thread.Sleep(250); }
				}
			}
			finally
			{
				try { Directory.Delete(tempDir, true); } catch (Exception) { }
			}

			if (exportPngs)
			{
				string textures = Path.Combine(dir, "textures");
				Directory.CreateDirectory(textures);

				foreach (var (atlasName, texture) in actor.Atlases)
					texture.GetImage().SavePng(Path.Combine(textures, ActorSource.Sanitize(atlasName) + ".png"));
			}

			File.WriteAllText(Path.Combine(dir, "report.txt"), Report(actor));
			return scenePath;
		}

		public static string Report(BakedActor actor)
		{
			var sb = new StringBuilder();
			sb.AppendLine("UbiArt2Godot report: " + actor.Name);
			sb.AppendLine("rules: " + (actor.LegendsRules ? "Rayman Legends" : "Origins / Jungle Run"));
			sb.AppendLine("fps " + actor.Options.Fps + ", scale " + actor.Options.Scale + ", step " + actor.Options.Step);
			sb.AppendLine("patches: " + actor.Patches.Count + ", atlases: " + actor.Atlases.Count + ", bones: " + actor.Skeleton.Count);
			foreach (string note in actor.Notes) sb.AppendLine("note: " + note);
			sb.AppendLine();

			foreach (BakedAnim a in actor.Anims)
			{
				sb.AppendLine(a.Name + ": " + (a.Ok ? a.Frames.Length + " frames, " + a.Series.Count + " patches" : "FAILED - " + a.Error));
				foreach (string w in a.Warnings.Take(20)) sb.AppendLine("    " + w);
			}

			return sb.ToString();
		}
	}
}
