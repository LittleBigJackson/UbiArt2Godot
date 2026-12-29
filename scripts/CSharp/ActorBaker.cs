using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using UbiArtExplorer.Formats;
using UbiArtExplorer.Scenes;

namespace UbiArt2Godot
{
	public enum RulesMode { Auto, Legends, Origins }

	public sealed class BakeOptions
	{
		public float Fps = 60f;          // the ANM stores no frame rate; frames are converted with this
		public float Scale = 64f;        // pixels per UbiArt unit
		public int Step = 1;             // sample every Nth ANM frame
		public RulesMode Rules = RulesMode.Auto;
		// Origins / Jungle Run: place joints with the bone lengths of the templates active in each BML entry
		// (ubi-canvas UpdateBoneLength). Fixes stretched limbs / face strokes when a pack has other bone lengths
		// than the skeleton (Livingstone). Turn it off if parts fly apart (Chrono).
		public bool ActiveBoneLengths = true;
	}

	/// <summary>One patch (a 6x6 Bezier grid) of one animation frame, already in Godot 2D space.</summary>
	public sealed class PatchSample
	{
		public Vector2[] Pos = Array.Empty<Vector2>();   // 49 points, pixels, y down
		public float Z;
		public float Alpha = 1f;
	}

	/// <summary>A patch keeps its identity across frames and animations: it becomes one Polygon2D.</summary>
	public sealed class BakedPatch
	{
		public int Id;
		public string Name = "";
		public int Atlas;                                // index into BakedActor.Atlases
		public Vector2[] Uv = Array.Empty<Vector2>();    // 49 points, normalized 0..1
		public float FirstZ;
		public bool Fades;                               // alpha is below 1 somewhere
	}

	/// <summary>One skeleton bone: the rest pose is local to its parent, in Godot 2D space and pixels.</summary>
	public sealed class BakedBone
	{
		public string Name = "";
		public int Parent = -1;
		public Transform2D Rest = Transform2D.Identity;
		public float Length;                             // pixels, along the bone's local x axis
	}

	public sealed class BakedAnim
	{
		public string Name = "";
		public float LengthFrames;
		public int[] Frames = Array.Empty<int>();
		public Dictionary<int, PatchSample?[]> Series = new();   // patch id -> one entry per frame (null = not drawn)
		public Transform2D[]?[]? BoneFrames;                     // frame -> local transform of every bone (null = not sampled)
		public List<string> Warnings = new();
		public string Error = "";
		public bool Ok => Error.Length == 0;
	}

	public sealed class BakedActor
	{
		public string Name = "";
		public BakeOptions Options = new();
		public bool LegendsRules;
		public List<(string Name, Texture2D Texture)> Atlases = new();
		public List<BakedPatch> Patches = new();         // sorted back to front by their first Z
		public List<BakedBone> Skeleton = new();         // empty = not exported
		public List<BakedAnim> Anims = new();
		public string DefaultAnimation = "";
		public List<string> Notes = new();
	}

	/// <summary>
	/// Loads an <see cref="ActorSource"/> and poses every chosen animation at every frame with
	/// <see cref="ActorPoser"/> (the same code the explorer previews with), keeping each patch's identity so
	/// the scene builder can turn it into one Polygon2D with animated vertices.
	/// Posing touches Godot textures, so it stays on the main thread and yields to the UI between slices.
	/// </summary>
	public static class ActorBaker
	{
		const int Grid = 6;
		const int GridPoints = (Grid + 1) * (Grid + 1);

		public static Texture2D? LoadTexture(string file)
		{
			try
			{
				if (UbiTexture.IsCookedTexturePath(file))
					return ImageTexture.CreateFromImage(UbiTexture.Decode(File.ReadAllBytes(file)));

				if (file.EndsWith(".ckd", StringComparison.OrdinalIgnoreCase))
					return SceneTextureLoader.Load(file);

				if (file.EndsWith(".dds", StringComparison.OrdinalIgnoreCase))
				{
					Image? dds = DdsLoader.Load(file);
					return dds == null ? null : ImageTexture.CreateFromImage(dds);
				}

				Image image = Image.LoadFromFile(file);
				return image == null || image.IsEmpty() ? null : ImageTexture.CreateFromImage(image);
			}
			catch (Exception e)
			{
				GD.PushWarning("Texture " + file + ": " + e.Message);
				return null;
			}
		}

		public static async Task<BakedActor> BakeAsync(
			ActorSource source,
			IReadOnlyList<AnimSource> animations,
			BakeOptions options,
			Func<float, string, Task> progress,
			CancellationToken cancel)
		{
			var result = new BakedActor { Name = source.Name, Options = options };
			result.Notes.AddRange(source.Notes);

			// ---- skeleton
			bool legends = source.FromTemplate;
			bool converted;

			string skeletonRead = LegendsConverter.PrepareForRead(source.SkeletonFile, LegendsConverter.FileKind.Skl, out converted);
			legends |= converted;
			AnimSkeleton skeleton = SklParser.Read(skeletonRead);

			// ---- banks (addressed by the template's bank id and by the PBK's own header id, like ActorLoader)
			var banksById = new Dictionary<uint, AnimPatchBank>();
			var texturesById = new Dictionary<uint, Texture2D>();
			var textureCache = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
			var atlasIndex = new Dictionary<Texture2D, int>();

			await progress(0f, "Loading packs and textures...");

			var banksByName = new Dictionary<string, AnimPatchBank>(StringComparer.OrdinalIgnoreCase);
			var texturesByBank = new Dictionary<AnimPatchBank, Texture2D>();

			foreach (BankSource entry in source.Banks)
			{
				string pbkRead = LegendsConverter.PrepareForRead(entry.PbkFile, LegendsConverter.FileKind.Pbk, out converted);
				legends |= converted;
				AnimPatchBank bank = PbkReader.Read(pbkRead, converted);

				if (entry.TextureFile == null) { result.Notes.Add("bank " + entry.Label + " has no texture; its patches are skipped"); continue; }

				if (!textureCache.TryGetValue(entry.TextureFile, out Texture2D? texture))
				{
					texture = LoadTexture(entry.TextureFile);
					if (texture == null) { result.Notes.Add("texture failed to load: " + entry.TextureFile); continue; }
					textureCache[entry.TextureFile] = texture;
				}

				if (!atlasIndex.ContainsKey(texture))
				{
					atlasIndex[texture] = result.Atlases.Count;
					result.Atlases.Add((ActorSource.Stem(entry.TextureFile), texture));
				}

				banksByName[ActorSource.Stem(entry.PbkFile)] = bank;
				texturesByBank[bank] = texture;

				uint own = bank.BankId.StringID;
				if (entry.TemplateBankId != 0)
				{
					banksById[entry.TemplateBankId] = bank;
					texturesById[entry.TemplateBankId] = texture;
				}

				if (!banksById.ContainsKey(own)) { banksById[own] = bank; texturesById[own] = texture; }
			}

			if (banksById.Count == 0) throw new InvalidDataException("No pack with a loadable texture.");

			legends = options.Rules switch { RulesMode.Legends => true, RulesMode.Origins => false, _ => legends };
			ActorPoser.LegendsMode = legends;
			ActorPoser.ZalAlphaDivisor = legends ? 255f : 49f;
			ActorPoser.UseActiveBoneLengths = options.ActiveBoneLengths;
			result.LegendsRules = legends;

			try { result.Skeleton = BuildSkeleton(skeleton, options.Scale); }
			catch (Exception e) { result.Notes.Add("skeleton not exported: " + e.Message); }

			// ---- bake
			var patchIds = new Dictionary<(AnimPatchBank, int, int), int>();
			var patches = new List<BakedPatch>();
			var clock = Stopwatch.StartNew();

			for (int a = 0; a < animations.Count; a++)
			{
				cancel.ThrowIfCancellationRequested();

				AnimSource anim = animations[a];
				var baked = new BakedAnim { Name = anim.Name };
				result.Anims.Add(baked);

				AnimTrack track;
				ActorPoser poser;

				try
				{
					track = ANMReader.Read(LegendsConverter.PrepareForRead(anim.File, LegendsConverter.FileKind.Anm, out _));
					if (track.Bml.Count == 0) throw new InvalidDataException("the animation has no BML entries");
					poser = new ActorPoser(skeleton, track);
					poser.BanksByName = banksByName;
					poser.TexturesByBank = texturesByBank;
				}
				catch (Exception e) { baked.Error = e.Message; continue; }

				baked.LengthFrames = track.Length;
				int frameCount = Math.Max(1, (int)Math.Ceiling(track.Length));
				int step = Math.Max(1, options.Step);
				baked.Frames = Enumerable.Range(0, (frameCount + step - 1) / step).Select(i => i * step).ToArray();
				if (result.Skeleton.Count > 0) baked.BoneFrames = new Transform2D[baked.Frames.Length][];

				int poseFailures = 0;
				string lastError = "";

				for (int fi = 0; fi < baked.Frames.Length; fi++)
				{
					List<ActorPoser.PatchDraw> draws;

					try { draws = poser.Pose(baked.Frames[fi], banksById, texturesById); }
					catch (Exception e) { poseFailures++; lastError = e.Message; continue; }

					foreach (ActorPoser.PatchDraw draw in draws)
					{
						if (draw.OwnerBank == null || !TryGrid(draw, options.Scale, out Vector2[] pos, out Vector2[] uv)) continue;

						var key = (draw.OwnerBank, draw.OwnerTemplate, draw.PatchIndex);

						if (!patchIds.TryGetValue(key, out int id))
						{
							id = patches.Count;
							patchIds[key] = id;

							patches.Add(new BakedPatch
							{
								Id = id,
								Name = "P" + id.ToString("000") + "_t" + draw.OwnerTemplate + "_p" + draw.PatchIndex,
								Atlas = atlasIndex.TryGetValue(draw.Texture, out int ai) ? ai : 0,
								Uv = uv,
								FirstZ = draw.Z
							});
						}

						if (draw.Alpha < 0.999f) patches[id].Fades = true;

						if (!baked.Series.TryGetValue(id, out PatchSample?[]? series))
							baked.Series[id] = series = new PatchSample?[baked.Frames.Length];

						series[fi] = new PatchSample { Pos = pos, Z = draw.Z, Alpha = draw.Alpha };
					}

					if (baked.BoneFrames != null)
					{
						try { baked.BoneFrames[fi] = LocalPose(poser.PoseSkeleton(baked.Frames[fi]), options.Scale); }
						catch (Exception) { /* this frame keeps the rest pose */ }
					}

					if (clock.ElapsedMilliseconds > 12)
					{
						float done = (a + (fi + 1f) / baked.Frames.Length) / animations.Count;
						await progress(done, "Posing " + anim.Name + " (" + (fi + 1) + "/" + baked.Frames.Length + ")");
						cancel.ThrowIfCancellationRequested();
						clock.Restart();
					}
				}

				baked.Warnings.AddRange(poser.Warnings);
				if (poseFailures == baked.Frames.Length) baked.Error = "every frame failed to pose: " + lastError;
				else if (poseFailures > 0) baked.Warnings.Add(poseFailures + " frame(s) failed to pose: " + lastError);
				else if (baked.Series.Count == 0) baked.Error = "the animation produced no geometry";
			}

			// back-to-front tie-break for patches of equal Z: first seen stays first
			result.Patches = patches.OrderBy(p => p.FirstZ).ThenBy(p => p.Id).ToList();
			result.DefaultAnimation = source.DefaultAnimation;
			if (result.Anims.All(x => x.Name != result.DefaultAnimation))
				result.DefaultAnimation = result.Anims.FirstOrDefault(x => x.Ok)?.Name ?? "";

			await progress(1f, "Baked " + result.Patches.Count + " patches");
			return result;
		}

		// ---- skeleton -> Skeleton2D data

		static float SafeScale(float v) => MathF.Abs(v) < 1e-3f ? (v < 0f ? -1e-3f : 1e-3f) : v;

		/// <summary>
		/// A bone's world transform in Godot space. UbiArt places a bone by position + angle and scales it on its own
		/// (the parent's scale only moves the child's origin), which is exactly an affine matrix, so no skew is lost:
		/// Godot rotation = -angle, y is mirrored the same way the patch vertices are.
		/// </summary>
		static Transform2D WorldOf(ActorPoser.SkeletonBonePose p, float scale)
		{
			float r = -p.Angle;
			Vector2 x = new Vector2(Mathf.Cos(r), Mathf.Sin(r)) * SafeScale(p.Scale.X);
			Vector2 y = new Vector2(-Mathf.Sin(r), Mathf.Cos(r)) * -SafeScale(p.Scale.Y);
			return new Transform2D(x, y, new Vector2(p.Position.X * scale, -p.Position.Y * scale));
		}

		/// <summary>Local transforms (relative to each bone's parent) for one posed skeleton.</summary>
		public static Transform2D[] LocalPose(ActorPoser.SkeletonBonePose[] pose, float scale)
		{
			var world = new Transform2D[pose.Length];
			var local = new Transform2D[pose.Length];

			for (int i = 0; i < pose.Length; i++) world[i] = WorldOf(pose[i], scale);
			for (int i = 0; i < pose.Length; i++)
				local[i] = pose[i].Parent >= 0 ? world[pose[i].Parent].AffineInverse() * world[i] : world[i];

			return local;
		}

		static List<BakedBone> BuildSkeleton(AnimSkeleton skeleton, float scale)
		{
			ActorPoser.SkeletonBonePose[] rest = new ActorPoser(skeleton, null).PoseSkeleton(0f);
			Transform2D[] local = LocalPose(rest, scale);

			var bones = new List<BakedBone>();
			var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

			for (int i = 0; i < rest.Length; i++)
			{
				string name = rest[i].Name.Length > 0 ? ActorSource.Sanitize(rest[i].Name) : "bone_" + i;
				string unique = name;
				for (int n = 2; !used.Add(unique); n++) unique = name + "_" + n;

				bones.Add(new BakedBone { Name = unique, Parent = rest[i].Parent, Rest = local[i], Length = Math.Max(0f, rest[i].BoneLength) * scale });
			}

			return bones;
		}

		/// <summary>
		/// ActorPoser emits each 6x6 patch as 72 triangles (cell by cell: p0,p2,p1 then p1,p2,p3). The 7x7 grid is
		/// read back from them, so one Polygon2D can keep 49 vertices and animate them.
		/// Positions go from UbiArt (y up) to Godot (y down) and are scaled.
		/// </summary>
		static bool TryGrid(ActorPoser.PatchDraw draw, float scale, out Vector2[] pos, out Vector2[] uv)
		{
			Vector2[] gridPos = new Vector2[GridPoints];
			Vector2[] gridUv = new Vector2[GridPoints];
			pos = gridPos;
			uv = gridUv;

			if (draw.Vertices.Count != Grid * Grid * 6 || draw.UVs.Count != draw.Vertices.Count) return false;

			void Set(int y, int x, int v)
			{
				int i = y * (Grid + 1) + x;
				Vector3 p = draw.Vertices[v];
				gridPos[i] = new Vector2(p.X * scale, -p.Y * scale);
				gridUv[i] = draw.UVs[v];
			}

			for (int y = 0; y < Grid; y++)
				for (int x = 0; x < Grid; x++)
				{
					int b = (y * Grid + x) * 6;
					Set(y, x, b);
					Set(y + 1, x, b + 1);
					Set(y, x + 1, b + 2);
					Set(y + 1, x + 1, b + 5);
				}

			return true;
		}
	}
}
