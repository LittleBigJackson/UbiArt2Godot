using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using UbiArtExplorer.Scenes;

namespace UbiArt2Godot
{
	public enum FriezeClass { Normal, LevelDesign, Atmosphere }

	public sealed class SceneOptions
	{
		public float Scale = 64f;                 // pixels per UbiArt unit (same default as the actor converter)
		public float ZScale = 100f;               // UbiArt Z -> z_index multiplier
		public bool ShowLevelDesign = false;      // collision / invisible friezes: kept in the scene, hidden unless ticked
		public float AtmosphereAlpha = 0.35f;     // fog / light friezes are translucent overlays in the game; the generated mesh is opaque, so they are faded when shown
		public bool ShowAtmosphere = false;        // fog, god rays, light fills (approximation: no light buffers in Godot 2D)
		public bool IncludeActors = true;         // actors as Marker2D placeholders that remember their template
		public bool PortableTextures = false;     // decompress DXT to RGBA8 (bigger files, works on every GPU)
		public bool NearestFilter = false;        // pixel-exact texture filtering instead of linear
		public bool SortByMeshCentre = false;     // off: sort by the frieze's own Z like UbiArt Explorer; on: add the middle of its vertex Z range (can put floors over actors)
		public bool UseVertexColors = true;       // the frieze's baked vertex colours (and colour factor); off = plain texture
		public bool RankZ = true;                 // when Z * ZScale would overflow z_index (+-4096), keep the layer order instead of clamping
		public Func<float, int>? ZMap;            // set by BuildScene
		public bool AddOutlines = false;          // closed Path2D per frieze: the terrain outline recovered from its mesh (off: not needed for most uses)
		public CollisionMode Collision = CollisionMode.LevelDesign;   // StaticBody2D built from that outline

		public SceneOptions Clone() => (SceneOptions)MemberwiseClone();
	}

	/// <summary>A frieze with everything needed to build its node: baked mesh, texture and blend hints.</summary>
	public sealed class FriezePiece
	{
		public int Index;
		public SceneFrieze Frieze = null!;
		public string Name = "";                  // unique, safe for a node name
		public FriezeClass Class;
		public Texture2D? Texture;
		public string TextureFile = "";
		public bool Additive;                     // light-like frieze (god rays, halos)
		public bool BacklightOnly;                // only feeds the backlight buffer in the game
		public string Problem = "";               // why it has no texture / no mesh, for the report
		public bool HasMesh => Frieze.HasMesh;
	}

	/// <summary>An .isc.ckd (or a standalone frieze file) read and resolved: ready to be built into nodes.</summary>
	public sealed class SceneModel
	{
		public string Name = "scene";
		public string SourceFile = "";
		public bool Origins;                      // Rayman Origins / Jungle Run layout
		public SceneData Data = new();
		public List<FriezePiece> Pieces = new();
		public List<string> Notes = new();

		/// <summary>Pure parsing, no Godot objects: safe on a worker thread.</summary>
		public static SceneModel ParseScene(byte[] bytes, string file, RulesMode layout = RulesMode.Auto)
		{
			bool origins = layout switch { RulesMode.Legends => false, RulesMode.Origins => true, _ => RoIscReader.LooksLikeOrigins(bytes) };
			return new SceneModel
			{
				Name = ActorSource.Sanitize(ActorSource.Stem(file)),
				SourceFile = file,
				Origins = origins,
				Data = origins ? RoIscReader.ReadScene(bytes) : ISCReader.Read(bytes)
			};
		}

		/// <summary>
		/// A standalone frieze file (.frz.ckd). It holds the same frieze record a scene holds, so the scene reader's
		/// frieze scan is reused. Experimental: only checked against how friezes sit inside scenes.
		/// </summary>
		public static SceneModel ParseFriezeFile(byte[] bytes, string file)
		{
			var model = new SceneModel
			{
				Name = ActorSource.Sanitize(ActorSource.Stem(file)),
				SourceFile = file,
				Data = ISCReader.Read(bytes)
			};

			// a frieze file has no sub-scenes: keep every frieze at its own transform
			foreach (SceneFrieze f in model.Data.Friezes)
			{
				f.WorldX = f.X; f.WorldY = f.Y; f.WorldZ = f.Z;
				f.WorldScaleX = f.ScaleX; f.WorldScaleY = f.ScaleY; f.WorldAngle = f.Angle; f.WorldFlipped = f.Flipped;
			}

			model.Data.Actors.Clear();
			return model;
		}

		/// <summary>
		/// Origins / Jungle Run: a sub-scene actor does not hold its scene, it names another .isc (the level's art, level design,
		/// graph and sound live in such files). Every one that can be found is read and merged into this model, placed by the
		/// sub-scene actor's transform, before the friezes are resolved. Pure parsing, safe to await from the UI thread.
		/// </summary>
		public async Task LoadSubScenesAsync(AssetIndex index, Func<float, string, Task> progress, CancellationToken cancel)
		{
			if (!Origins) return;

			const int MaxDepth = 6, MaxScenes = 400;
			var depth = new Dictionary<SceneActor, int>();
			var expanded = new HashSet<SceneActor>();
			int loaded = 0, missing = 0;
			var clock = System.Diagnostics.Stopwatch.StartNew();

			for (int i = 0; i < Data.Actors.Count && loaded < MaxScenes; i++)
			{
				cancel.ThrowIfCancellationRequested();

				SceneActor parent = Data.Actors[i];
				string sceneFile = parent.IsSubScene ? RoIscReader.SceneFileOf(parent) : "";
				if (!parent.IsSubScene || sceneFile.Length == 0 || !expanded.Add(parent)) continue;

				int level = depth.TryGetValue(parent, out int known) ? known : 0;
				if (level >= MaxDepth) continue;

				var (file, _) = index.Resolve(sceneFile);
				if (file == null) { missing++; Notes.Add("sub-scene not found: " + sceneFile); continue; }

				SceneData sub;

				try
				{
					byte[] bytes = await Task.Run(() => File.ReadAllBytes(file));
					sub = await Task.Run(() => RoIscReader.ReadScene(bytes));
				}
				catch (Exception e) { Notes.Add("sub-scene " + sceneFile + ": " + e.Message); continue; }

				loaded++;
				int actorBase = Data.Actors.Count;

				foreach (SceneActor a in sub.Actors)
				{
					(a.WorldX, a.WorldY, a.WorldZ, a.WorldScaleX, a.WorldScaleY, a.WorldAngle) =
						PlaceUnder(parent, a.WorldX, a.WorldY, a.WorldZ, a.WorldScaleX, a.WorldScaleY, a.WorldAngle);
					a.Parent = a.Parent >= 0 ? actorBase + a.Parent : i;
					depth[a] = level + 1;
					Data.Actors.Add(a);
				}

				foreach (SceneFrieze f in sub.Friezes)
				{
					(f.WorldX, f.WorldY, f.WorldZ, f.WorldScaleX, f.WorldScaleY, f.WorldAngle) =
						PlaceUnder(parent, f.WorldX, f.WorldY, f.WorldZ, f.WorldScaleX, f.WorldScaleY, f.WorldAngle);
					f.Parent = f.Parent >= 0 ? actorBase + f.Parent : i;
					Data.Friezes.Add(f);
				}

				if (clock.ElapsedMilliseconds > 12)
				{
					await progress(Math.Min(1f, (i + 1f) / Math.Max(1, Data.Actors.Count)), "Loading sub-scenes (" + loaded + ")");
					clock.Restart();
				}
			}

			if (loaded > 0) Notes.Add(loaded + " sub-scene file(s) merged into the scene");
			if (missing > 0) Notes.Add(missing + " sub-scene file(s) not found in the game data folder");
		}

		// a child's transform (given in its scene) expressed in the world of the sub-scene actor that holds the scene
		static (float X, float Y, float Z, float Sx, float Sy, float A) PlaceUnder(SceneActor p, float x, float y, float z, float sx, float sy, float a)
		{
			float lx = x * p.WorldScaleX, ly = y * p.WorldScaleY;
			float cos = MathF.Cos(p.WorldAngle), sin = MathF.Sin(p.WorldAngle);
			return (p.WorldX + lx * cos - ly * sin, p.WorldY + lx * sin + ly * cos, p.WorldZ + z, p.WorldScaleX * sx, p.WorldScaleY * sy, p.WorldAngle + a);
		}

		/// <summary>Finds every frieze's config, texture and blend hints. Main thread: textures are Godot objects.</summary>
		public async Task ResolveAsync(AssetIndex? index, Func<float, string, Task> progress, CancellationToken cancel)
		{
			Pieces.Clear();

			var assetCache = new Dictionary<string, SourceAssets>(StringComparer.OrdinalIgnoreCase);
			var textureCache = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase);
			var configCache = new Dictionary<string, (RoFcg? Config, (float H, float L)? Size)>(StringComparer.OrdinalIgnoreCase);
			var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var clock = System.Diagnostics.Stopwatch.StartNew();

			for (int i = 0; i < Data.Friezes.Count; i++)
			{
				cancel.ThrowIfCancellationRequested();

				SceneFrieze f = Data.Friezes[i];
				string baseName = ActorSource.Sanitize(f.Name.Length > 0 ? f.Name : "frieze");
				names[baseName] = names.TryGetValue(baseName, out int used) ? used + 1 : 1;

				var piece = new FriezePiece
				{
					Index = i,
					Frieze = f,
					Name = names[baseName] == 1 ? baseName : baseName + "_" + names[baseName],
					Class = FriezeBuilder.Classify(f.ConfigPath)
				};

				if (index == null || f.ConfigPath.Length == 0)
				{
					piece.Problem = "no game data folder: no texture";
				}
				else
				{
					string key = SceneAssetResolver.Key(AssetKind.FriezeConfig, f.ConfigPath);
					if (!assetCache.TryGetValue(key, out SourceAssets? assets))
						assetCache[key] = assets = SceneAssetResolver.Gather(f.ConfigPath, AssetKind.FriezeConfig, index);

					// Origins / Jungle Run: the config's texture slots and strip size (read once per config)
					RoFcg? fcg = null;
					(float H, float L)? size = null;

					if (f.Synthetic && assets.Source.FilePath != null)
					{
						if (!configCache.TryGetValue(key, out var parsed))
						{
							try
							{
								byte[] fcgBytes = File.ReadAllBytes(assets.Source.FilePath);
								(float H, float L)? measured = RoIscReader.TryReadConfigSize(fcgBytes, out float h, out float l) ? (h, l) : null;
								parsed = (RoFcg.Read(fcgBytes), measured);
							}
							catch (Exception) { parsed = (null, null); }
							configCache[key] = parsed;
						}

						(fcg, size) = parsed;
					}

					// material hints: the same heuristic the explorer uses (shader names)
					string materials = string.Concat(assets.Deps
						.Where(m => m.Kind == AssetKind.Material)
						.Select(m => m.UbiPath.ToLowerInvariant() + ";"));

					piece.BacklightOnly = materials.Contains("/backlight.msh") || materials.Contains("/frontlight.msh") ||
						f.ConfigPath.ToLowerInvariant().Contains("lightfill");
					piece.Additive = materials.Contains("add") || FriezeBuilder.IsAdditiveSource(f.ConfigPath);

					// A level-design frieze is drawn with its own "_ld" texture. The first texture in the file is the fill one
					// (groundfill_08m00 = an 8 m tile), which made level-design strips 8x too thick.
					string? wanted = piece.Class == FriezeClass.LevelDesign ? fcg?.LevelDesignTexture : null;
					IEnumerable<AssetRef> deps = wanted == null
						? assets.Deps
						: assets.Deps.OrderBy(m => AssetIndex.Normalize(m.UbiPath) == AssetIndex.Normalize(wanted) ? 0 : 1);   // stable

					foreach (AssetRef dep in deps)
					{
						if (dep.Kind != AssetKind.Texture || !dep.Found) continue;

						if (!textureCache.TryGetValue(dep.FilePath!, out Texture2D? texture))
							textureCache[dep.FilePath!] = texture = SceneTextureLoader.Load(dep.FilePath!);

						if (texture == null) continue;
						piece.Texture = texture;
						piece.TextureFile = dep.FilePath!;
						break;
					}

					if (assets.Source.FilePath == null) piece.Problem = "frieze config not found: " + f.ConfigPath;
					else if (piece.Texture == null) piece.Problem = "no texture found for " + f.ConfigPath;

					// Origins / Jungle Run: the mesh is generated from the outline, the config's strip size and the texture size
					if (f.Synthetic && assets.Source.FilePath != null)
					{
						if (size != null) { f.CfgHeight = size.Value.H; f.CfgLength = size.Value.L; }
						if (piece.Texture != null || size != null)
							RoIscReader.RebuildMesh(f, piece.Texture?.GetWidth() ?? 0, piece.Texture?.GetHeight() ?? 0);
					}
				}

				if (!f.HasMesh && piece.Problem.Length == 0) piece.Problem = "no baked mesh (collision-only or unknown layout)";

				Pieces.Add(piece);

				if (clock.ElapsedMilliseconds > 12)
				{
					await progress((i + 1f) / Math.Max(1, Data.Friezes.Count), "Resolving friezes (" + (i + 1) + "/" + Data.Friezes.Count + ")");
					clock.Restart();
				}
			}
		}
	}

	/// <summary>Builds the Godot nodes for friezes. Shared by the scene converter and the standalone frieze converter.</summary>
	public static class FriezeBuilder
	{
		public static FriezeClass Classify(string config)
		{
			string t = config.Replace('\\', '/').ToLowerInvariant();
			string file = t.Substring(t.LastIndexOf('/') + 1);

			if (t.Contains("leveldesignelements") || t.Contains("/ldfrieze/") || t.Contains("invisible") || t.Contains("/collision") ||
				file.StartsWith("ld_"))
				return FriezeClass.LevelDesign;

			if (t.Contains("atmosphericeffect") || t.Contains("simplecolor_fill") || t.Contains("haloscrollfill") ||
				t.Contains("firescrollfill") || t.Contains("particlesuspension") || t.Contains("godray") ||
				t.Contains("frontlight") || t.Contains("backlight") || t.Contains("lightfill"))
				return FriezeClass.Atmosphere;

			return FriezeClass.Normal;
		}

		public static bool IsAdditiveSource(string source)
		{
			string t = source.ToLowerInvariant();
			return t.Contains("/lightsurface/") || t.Contains("godray") || t.Contains("haloscrollfill");
		}

		public static int ToZ(float z, SceneOptions o) => o.ZMap != null ? o.ZMap(z) : Math.Clamp((int)MathF.Round(z * o.ZScale), -4096, 4096);

		/// <summary>The depth a frieze is sorted by: its Z plus (optionally) the middle of its vertex Z range.</summary>
		public static float SortZ(SceneFrieze f, SceneOptions o)
		{
			float centre = 0f;
			if (o.SortByMeshCentre && f.Vertices.Count > 0)
				centre = (f.Vertices.Min(v => v.Z) + f.Vertices.Max(v => v.Z)) * 0.5f;
			return f.WorldZ + centre;
		}

		/// <summary>Shared per-build state: one additive material, one decompressed copy per texture.</summary>
		public sealed class Context
		{
			public readonly SceneOptions Options;
			readonly CanvasItemMaterial _additive = new() { BlendMode = CanvasItemMaterial.BlendModeEnum.Add };
			readonly Dictionary<Texture2D, Texture2D> _portable = new();

			public Context(SceneOptions options) { Options = options; }

			public CanvasItemMaterial Additive => _additive;

			public Texture2D Prepare(Texture2D texture)
			{
				if (!Options.PortableTextures) return texture;
				if (_portable.TryGetValue(texture, out Texture2D? known)) return known;

				Texture2D copy = SceneBuilder.Compact(texture);
				_portable[texture] = copy;
				return copy;
			}
		}

		/// <summary>
		/// One Polygon2D per frieze (the baked triangle mesh, UVs in pixels, vertex colours with the frieze's colour factor).
		/// placed = true puts it at its world transform and Z; false leaves it at the origin (standalone frieze files).
		/// Vertex depth inside a frieze is dropped: Godot 2D layers by z_index per node.
		/// Returns null when the frieze has no mesh.
		/// </summary>
		public static Polygon2D? Build(FriezePiece piece, Context ctx, bool placed)
		{
			SceneFrieze f = piece.Frieze;
			if (!f.HasMesh) return null;

			SceneOptions o = ctx.Options;
			Texture2D? texture = piece.Texture == null ? null : ctx.Prepare(piece.Texture);
			Vector2 size = texture != null ? texture.GetSize() : Vector2.One;

			int count = f.Vertices.Count;
			var points = new Vector2[count];
			var uvs = new Vector2[count];
			var colors = new Color[count];

			for (int i = 0; i < count; i++)
			{
				FriezeVertex v = f.Vertices[i];
				points[i] = new Vector2(v.X * o.Scale, -v.Y * o.Scale);
				uvs[i] = new Vector2(v.U * size.X, v.V * size.Y);
				colors[i] = new Color(
					((v.Argb >> 16) & 0xFF) / 255f * f.ColorR,
					((v.Argb >> 8) & 0xFF) / 255f * f.ColorG,
					(v.Argb & 0xFF) / 255f * f.ColorB,
					((v.Argb >> 24) & 0xFF) / 255f * f.ColorA);
			}

			var triangles = new Godot.Collections.Array();
			for (int i = 0; i + 2 < f.Indices.Count; i += 3)
				triangles.Add(new[] { f.Indices[i], f.Indices[i + 1], f.Indices[i + 2] });

			var node = new Polygon2D
			{
				Name = piece.Name,
				Polygon = points,
				UV = uvs,
				Polygons = triangles,
				Texture = texture,
				TextureRepeat = CanvasItem.TextureRepeatEnum.Enabled,  // frieze UVs run past 0..1 (tiling)
				TextureFilter = o.NearestFilter ? CanvasItem.TextureFilterEnum.Nearest : CanvasItem.TextureFilterEnum.Linear
			};

			if (o.UseVertexColors) node.VertexColors = colors;
			if (piece.Additive) node.Material = ctx.Additive;

			// the spline is not stored in the cooked scene, only the mesh built from it: its boundary is the terrain outline
			bool collide = o.Collision == CollisionMode.All || (o.Collision == CollisionMode.LevelDesign && piece.Class == FriezeClass.LevelDesign);

			// Origins / Jungle Run store the real control points: use them as the outline; elsewhere recover it from the mesh
			bool spline = o.AddOutlines && f.Synthetic && f.Outline.Count >= 2;
			if (spline) FriezeOutline.AddSpline(node, f.Outline, o.Scale, f.Loop);

			if ((o.AddOutlines && !spline) || collide)
			{
				List<FriezeOutline.Loop> loops = FriezeOutline.Extract(points, f.Indices.Select(i => (int)i).ToList());
				if (o.AddOutlines && !spline) FriezeOutline.AddPaths(node, loops);
				if (collide && FriezeOutline.BuildCollision(loops) is StaticBody2D body) node.AddChild(body);
			}

			// drawn in the game only through buffers Godot 2D does not have, or never drawn at all
			bool hidden = piece.BacklightOnly ||
				(piece.Class == FriezeClass.LevelDesign && !o.ShowLevelDesign) ||
				(piece.Class == FriezeClass.Atmosphere && !o.ShowAtmosphere);
			node.Visible = !hidden;
			if (piece.Class == FriezeClass.Atmosphere && f.Synthetic) node.Modulate = new Color(1f, 1f, 1f, o.AtmosphereAlpha);

			node.SetMeta("ubi_config", f.ConfigPath);
			node.SetMeta("ubi_class", piece.Class.ToString());
			node.SetMeta("ubi_z", f.WorldZ);

			if (placed)
			{
				// y is mirrored like the actor vertices: the local mesh above, then the transform here
				node.Position = new Vector2(f.WorldX * o.Scale, -f.WorldY * o.Scale);
				node.Rotation = -f.WorldAngle;
				node.Scale = new Vector2((f.WorldFlipped ? -1f : 1f) * (f.WorldScaleX == 0f ? 1f : f.WorldScaleX), f.WorldScaleY == 0f ? 1f : f.WorldScaleY);
				node.ZIndex = ToZ(SortZ(f, o), o);
			}

			return node;
		}
	}

	/// <summary>Builds and saves whole scenes (every frieze inline) and standalone frieze scenes.</summary>
	public static class SceneConverter
	{
		/// <summary>
		/// Origins levels spread their layers over a much deeper Z range than z_index can hold (+-4096). If the range fits it is
		/// kept (centred); if not, every distinct depth gets its own z_index in the same order, so layers never merge.
		/// </summary>
		static Func<float, int>? BuildZMap(SceneModel model, SceneOptions o)
		{
			if (!o.RankZ) return null;

			var values = new SortedSet<float>();
			foreach (FriezePiece p in model.Pieces)
				if (p.HasMesh) values.Add(FriezeBuilder.SortZ(p.Frieze, o));
			if (o.IncludeActors)
				foreach (SceneActor a in model.Data.Actors) values.Add(a.WorldZ);
			values.RemoveWhere(float.IsNaN);
			if (values.Count == 0) return null;

			float mid = (values.Max + values.Min) * 0.5f;
			if ((values.Max - values.Min) * o.ZScale <= 8000f)
				return z => Math.Clamp((int)MathF.Round((z - mid) * o.ZScale), -4096, 4096);

			var rank = new Dictionary<float, int>();
			int i = 0;
			foreach (float v in values) rank[v] = i++;
			int step = values.Count > 1 ? Math.Clamp(8000 / (values.Count - 1), 1, 100) : 1;
			int half = (values.Count - 1) * step / 2;
			return z => rank.TryGetValue(z, out int r) ? r * step - half : 0;
		}

		/// <summary>Node2D root with a "Friezes" group and (optionally) an "Actors" group of Marker2D placeholders.</summary>
		public static Node2D BuildScene(SceneModel model, SceneOptions options, out Dictionary<int, Polygon2D> friezeNodes,
			IReadOnlyDictionary<string, ConvertedActor>? converted = null)
		{
			options = options.Clone();
			options.ZMap = BuildZMap(model, options);
			var ctx = new FriezeBuilder.Context(options);
			friezeNodes = new Dictionary<int, Polygon2D>();

			var root = new Node2D { Name = ActorSource.Sanitize(model.Name) };
			var friezes = new Node2D { Name = "Friezes" };
			root.AddChild(friezes);

			foreach (FriezePiece piece in model.Pieces)
			{
				Polygon2D? node = FriezeBuilder.Build(piece, ctx, placed: true);
				if (node == null) continue;
				friezes.AddChild(node);
				friezeNodes[piece.Index] = node;
			}

			if (options.IncludeActors && model.Data.Actors.Count > 0)
			{
				var actors = new Node2D { Name = "Actors" };
				root.AddChild(actors);
				var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

				foreach (SceneActor a in model.Data.Actors)
				{
					string baseName = ActorSource.Sanitize(a.Name.Length > 0 ? a.Name : "actor");
					names[baseName] = names.TryGetValue(baseName, out int used) ? used + 1 : 1;

					string nodeName = names[baseName] == 1 ? baseName : baseName + "_" + names[baseName];

					if (converted != null && !a.IsSubScene && a.TemplatePath.Length > 0 &&
						converted.TryGetValue(SceneActorConverter.Key(a.TemplatePath), out ConvertedActor? actor) && actor.Scene != null)
					{
						var instance = actor.Scene.Instantiate<Node2D>();
						instance.Name = nodeName;
						instance.Position = new Vector2(a.WorldX * options.Scale, -a.WorldY * options.Scale);
						instance.Rotation = -a.WorldAngle;
						instance.Scale = new Vector2(
							(a.WorldScaleX == 0f ? 1f : a.WorldScaleX) * actor.TemplateScale.X * (a.WorldFlipped != actor.TemplateFlip ? -1f : 1f),
							(a.WorldScaleY == 0f ? 1f : a.WorldScaleY) * actor.TemplateScale.Y);
						instance.ZIndex = FriezeBuilder.ToZ(a.WorldZ, options);
						instance.SetMeta("ubi_template", a.TemplatePath);
						actors.AddChild(instance);
						continue;
					}

					var marker = new Marker2D
					{
						Name = nodeName,
						Position = new Vector2(a.WorldX * options.Scale, -a.WorldY * options.Scale),
						Rotation = -a.WorldAngle,
						Scale = new Vector2(a.WorldFlipped ? -1f : 1f, 1f),
						ZIndex = FriezeBuilder.ToZ(a.WorldZ, options)
					};

					marker.SetMeta("ubi_template", a.TemplatePath);
					marker.SetMeta("ubi_subscene", a.IsSubScene);
					marker.SetMeta("ubi_scale", new Vector2(a.WorldScaleX, a.WorldScaleY));
					actors.AddChild(marker);
				}
			}

			return root;
		}

		/// <summary>Writes the scene, optionally every frieze as its own scene (pieces), and a report. Returns the scene path.</summary>
		public static string SaveScene(SceneModel model, SceneOptions options, string folder, bool text, bool separateFriezes, bool exportPngs = false,
			IReadOnlyDictionary<string, ConvertedActor>? actors = null)
		{
			string name = ActorSource.Sanitize(model.Name);
			string dir = Path.Combine(folder, name);
			Directory.CreateDirectory(dir);

			Node2D root = BuildScene(model, options, out _, actors);
			string scenePath = Path.Combine(dir, name + (text ? ".tscn" : ".scn"));
			scenePath = SceneWriter.Save(root, scenePath, text);

			if (separateFriezes)
				SaveFriezes(model, model.Pieces.Where(p => p.HasMesh).Select(p => p.Index).ToList(), options, Path.Combine(dir, "friezes"), text);

			if (exportPngs) ExportTextures(model, dir);

			File.WriteAllText(Path.Combine(dir, "report.txt"), Report(model, options));
			return scenePath;
		}

		/// <summary>The atlases / tiles the friezes use, as PNGs next to the scene (the scene itself embeds them).</summary>
		static void ExportTextures(SceneModel model, string dir)
		{
			string folder = Path.Combine(dir, "textures");
			Directory.CreateDirectory(folder);
			var done = new HashSet<Texture2D>();
			var names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

			foreach (FriezePiece piece in model.Pieces)
			{
				if (piece.Texture == null || !done.Add(piece.Texture)) continue;

				Image image = piece.Texture.GetImage();
				if (image.IsCompressed()) image.Decompress();

				string stem = ActorSource.Sanitize(ActorSource.Stem(piece.TextureFile));
				names[stem] = names.TryGetValue(stem, out int n) ? n + 1 : 1;
				image.SavePng(Path.Combine(folder, (names[stem] == 1 ? stem : stem + "_" + names[stem]) + ".png"));
			}
		}

		/// <summary>Each chosen frieze as its own scene (a Polygon2D at the origin). Returns the files written.</summary>
		public static List<string> SaveFriezes(SceneModel model, IEnumerable<int> pieceIndices, SceneOptions options, string folder, bool text)
		{
			Directory.CreateDirectory(folder);
			var written = new List<string>();
			var ctx = new FriezeBuilder.Context(options);

			foreach (int index in pieceIndices)
			{
				FriezePiece piece = model.Pieces[index];
				Polygon2D? node = FriezeBuilder.Build(piece, ctx, placed: false);
				if (node == null) continue;

				node.Visible = true;   // a standalone piece is always visible; the class stays in its metadata
				string path = Path.Combine(folder, piece.Name + (text ? ".tscn" : ".scn"));
				try
				{
					path = SceneWriter.Save(node, path, text);
				}
				catch (IOException e)
				{
					// find out whether the outline / collision children are what Godot refuses to write
					GD.PushWarning("Frieze " + piece.Name + " could not be saved (" + e.Message + "); retrying without outline and collision nodes.");

					SceneOptions plain = options.Clone();
					plain.AddOutlines = false;
					plain.Collision = CollisionMode.None;

					Polygon2D? bare = FriezeBuilder.Build(piece, new FriezeBuilder.Context(plain), placed: false);
					if (bare == null) throw;

					bare.Visible = true;
					path = SceneWriter.Save(bare, path, text);
					GD.PushWarning("Frieze " + piece.Name + " saved without outline / collision: those nodes are the problem.");
				}

				written.Add(path);
			}

			return written;
		}

		public static string Report(SceneModel model, SceneOptions options)
		{
			var sb = new StringBuilder();
			sb.AppendLine("UbiArt2Godot scene report: " + model.Name);
			sb.AppendLine("source: " + model.SourceFile);
			sb.AppendLine("layout: " + (model.Origins ? "Origins / Jungle Run" : "Rayman Legends"));
			sb.AppendLine("actors: " + model.Data.Actors.Count + " (" + model.Data.Actors.Count(a => a.IsSubScene) + " sub-scenes), hierarchy " +
				(model.Data.HierarchyOk ? "rebuilt" : "NOT rebuilt (positions are local)"));
			sb.AppendLine("friezes: " + model.Pieces.Count + ", with a mesh: " + model.Pieces.Count(p => p.HasMesh) +
				", with a texture: " + model.Pieces.Count(p => p.Texture != null));
			if (model.Pieces.Any(p => p.HasMesh))
			{
				var zs = model.Pieces.Where(p => p.HasMesh).Select(p => FriezeBuilder.SortZ(p.Frieze, options)).ToList();
				sb.AppendLine("frieze depth: " + zs.Min().ToString("0.##") + " .. " + zs.Max().ToString("0.##") + " (" + zs.Distinct().Count() + " distinct), z x" + options.ZScale +
					(options.RankZ && (zs.Max() - zs.Min()) * options.ZScale > 8000f ? " -> too deep for z_index, layers ranked" : ""));
			}
			sb.AppendLine("scale " + options.Scale + " px/unit, z x" + options.ZScale);
			sb.AppendLine("outlines " + (options.AddOutlines ? "on" : "off") + ", collision " + options.Collision +
				", z sort " + (options.SortByMeshCentre ? "mesh centre" : "frieze origin") + ", filter " + (options.NearestFilter ? "nearest" : "linear") + ", vertex colours " + (options.UseVertexColors ? "on" : "off"));
			foreach (string note in model.Notes) sb.AppendLine("note: " + note);
			sb.AppendLine();

			foreach (FriezePiece p in model.Pieces.Where(p => p.Problem.Length > 0))
				sb.AppendLine(p.Name + " [" + p.Class + "]: " + p.Problem);

			return sb.ToString();
		}
	}

	/// <summary>Packs and saves a node tree. Shared by every converter in this project.</summary>
	public static class SceneWriter
	{
		public static void SetOwnerRecursive(Node node, Node owner)
		{
			foreach (Node child in node.GetChildren())
			{
				child.Owner = owner;
				// an instanced scene keeps its own children: owning them would copy them into this scene
				if (child.SceneFilePath.Length == 0) SetOwnerRecursive(child, owner);
			}
		}

		/// <summary>Saves to a temp folder first and moves the finished file into place, so the editor's file scan
		/// (or OneDrive / antivirus) never sees a half-written scene. The root is freed.</summary>
		/// <returns>The path actually written. It differs from <paramref name="scenePath"/> (.scn instead of .tscn) when the
		/// text save failed and the binary fallback was used.</returns>
		public static string Save(Node root, string scenePath, bool text)
		{
			SetOwnerRecursive(root, root);

			var packed = new PackedScene();
			Error error = packed.Pack(root);
			root.Free();
			if (error != Error.Ok) throw new IOException("PackedScene.Pack failed: " + error);

			Directory.CreateDirectory(Path.GetDirectoryName(scenePath)!);

			string tempDir = Path.Combine(Path.GetTempPath(), "ubiart2godot_" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(tempDir);
			string tempScene = Path.Combine(tempDir, Path.GetFileName(scenePath));

			try
			{
				error = ResourceSaver.Save(packed, tempScene.Replace('\\', '/'),
					text ? ResourceSaver.SaverFlags.None : ResourceSaver.SaverFlags.Compress);

				// A .tscn embeds every texture as base64 text; a big atlas can make Godot's text saver fail with CantCreate.
				// The binary format handles it, so fall back to .scn rather than losing the scene.
				if (error != Error.Ok && text)
				{
					string binaryName = Path.GetFileNameWithoutExtension(scenePath) + ".scn";
					string binaryTemp = Path.Combine(tempDir, binaryName);
					Error binary = ResourceSaver.Save(packed, binaryTemp.Replace('\\', '/'), ResourceSaver.SaverFlags.Compress);

					if (binary == Error.Ok)
					{
						GD.PushWarning("Text save of " + Path.GetFileName(scenePath) + " failed (" + error + "); saved as binary .scn instead.");
						tempScene = binaryTemp;
						scenePath = Path.Combine(Path.GetDirectoryName(scenePath)!, binaryName);
						error = Error.Ok;
					}
				}

				if (error != Error.Ok) throw new IOException("Saving " + tempScene + " failed: " + error);

				for (int attempt = 0; ; attempt++)
				{
					try { File.Move(tempScene, scenePath, true); break; }
					catch (IOException) when (attempt < 4) { Thread.Sleep(250); }
				}

				return scenePath;
			}
			finally
			{
				try { Directory.Delete(tempDir, true); } catch (Exception) { }
			}
		}
	}
}
