using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using UbiArtExplorer.Formats;
using UbiArtExplorer.Scenes;

namespace UbiArt2Godot
{
	/// <summary>A converted actor, ready to be instanced into a level.</summary>
	public sealed class ConvertedActor
	{
		public string ScenePath = "";
		public PackedScene? Scene;                 // null = saved outside the project, so it cannot be referenced
		public Vector2 TemplateScale = Vector2.One;
		public bool TemplateFlip;
	}

	/// <summary>Bakes every chosen actor template of a scene once and saves it as its own Godot scene.</summary>
	public static class SceneActorConverter
	{
		public static string Key(string templatePath) => AssetIndex.Normalize(templatePath);

		public static async Task<Dictionary<string, ConvertedActor>> ConvertAsync(
			IReadOnlyList<string> templates, AssetIndex index, BakeOptions bake, BuildOptions build,
			bool defaultAnimationOnly, string? folder, bool text, bool exportPngs, Action<string> log,   // folder null = preview, nothing is written
			Func<float, string, Task> progress, CancellationToken cancel)
		{
			var result = new Dictionary<string, ConvertedActor>();
			var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			var report = new StringBuilder();

			for (int i = 0; i < templates.Count; i++)
			{
				cancel.ThrowIfCancellationRequested();
				string template = templates[i];
				string label = "Actor " + (i + 1) + "/" + templates.Count + ": " + ActorSource.Stem(template);
				await progress((float)i / templates.Count, label);

				try
				{
					ActorSource source = Load(template, index, out ActorTemplateInfo? info);

					KeepReadableBanks(source, template, log);

					Task<BakedActor> Bake(List<AnimSource> list) => ActorBaker.BakeAsync(source, list, bake,
						(f, s) => progress((i + f) / templates.Count, label + " - " + s), cancel);

					BakedActor? baked = null;

					if (!defaultAnimationOnly) baked = await Bake(source.Animations);
					else
					{
						// like UbiArt Explorer: the default first, then the calmest others, until one of them draws
						var candidates = source.Animations
							.OrderBy(a => a.IsDefault ? 0 : 1)
							.ThenBy(a => ActorSource.RestPoseScore(a.Name))
							.ThenBy(a => a.Name.Length)
							.Take(12);

						foreach (AnimSource candidate in candidates)
						{
							baked = await Bake(new List<AnimSource> { candidate });
							if (baked.Anims.Any(a => a.Ok)) break;
						}
					}

					if (baked == null || !baked.Anims.Any(a => a.Ok))
						throw new InvalidDataException("no animation could be baked: " +
							(baked?.Anims.FirstOrDefault()?.Error ?? "the template lists none that were found"));

					log("Actor baked: " + ActorSource.Stem(template) + " (" + baked.Patches.Count + " patches)");

					// two templates from different folders can share a file name
					string stem = ActorSource.Sanitize(ActorSource.Stem(template));
					string unique = stem;
					for (int n = 2; !names.Add(unique); n++) unique = stem + "_" + n;
					baked.Name = unique;

					var converted = new ConvertedActor();

					if (folder == null) converted.Scene = Pack(SceneBuilder.Build(baked, build));
					else converted.ScenePath = SceneBuilder.Save(baked, build, folder, text, exportPngs);

					if (info != null)
					{
						converted.TemplateScale = new Vector2(info.ScaleX, info.ScaleY);
						converted.TemplateFlip = info.Flip;
					}

					string local = folder == null ? "" : ProjectSettings.LocalizePath(converted.ScenePath.Replace('\\', '/'));
					if (local.StartsWith("res://"))
						converted.Scene = ResourceLoader.Load<PackedScene>(local, "", ResourceLoader.CacheMode.Replace);

					result[Key(template)] = converted;
					report.AppendLine("OK      " + template + " -> " + unique);
				}
				catch (OperationCanceledException) { throw; }
				catch (Exception e)
				{
					report.AppendLine("SKIPPED " + template + ": " + e.Message);
					log("Actor skipped: " + template + ": " + e.Message);
				}
			}

			if (folder != null)
			{
				Directory.CreateDirectory(folder);
				File.WriteAllText(Path.Combine(folder, "actors_report.txt"), report.ToString());
			}
			return result;
		}

		// one pack that does not parse must not lose the whole actor
		static void KeepReadableBanks(ActorSource source, string template, Action<string> log)
		{
			source.Banks.RemoveAll(bank =>
			{
				try
				{
					string read = LegendsConverter.PrepareForRead(bank.PbkFile, LegendsConverter.FileKind.Pbk, out bool converted);
					PbkReader.Read(read, converted);
					return false;
				}
				catch (Exception e)
				{
					log(ActorSource.Stem(template) + ": pack " + bank.Label + " skipped: " + e.Message);
					return true;
				}
			});
		}

		// an in-memory scene, so the preview can instance an actor without saving it
		static PackedScene Pack(Node2D root)
		{
			SceneWriter.SetOwnerRecursive(root, root);
			var packed = new PackedScene();
			Error error = packed.Pack(root);
			root.Free();
			if (error != Error.Ok) throw new IOException("PackedScene.Pack failed: " + error);
			return packed;
		}

		static ActorSource Load(string template, AssetIndex index, out ActorTemplateInfo? info)
		{
			info = null;
			SourceAssets assets = SceneAssetResolver.Gather(template, AssetKind.Template, index);
			string file = assets.Source.FilePath ?? throw new FileNotFoundException("template not found");

			// an .act is a wrapper: bake the template it points at
			if (template.EndsWith(".act", StringComparison.OrdinalIgnoreCase))
			{
				AssetRef? wrapped = assets.Deps
					.Where(d => d.Kind == AssetKind.Template && d.Found)
					.OrderBy(d => d.UbiPath.Contains("/fx/", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
					.FirstOrDefault();
				if (wrapped != null) file = wrapped.FilePath!;
			}

			info = ActorTemplateReader.Read(File.ReadAllBytes(file));
			if (info != null) return ActorSource.FromActorTemplate(index, file);

			// not a Legends template (e.g. Origins): try the files the template lists
			List<string> Files(AssetKind kind) => assets.Deps.Where(d => d.Kind == kind && d.Found).Select(d => d.FilePath!).ToList();

			List<string> skeletons = Files(AssetKind.Skeleton), packs = Files(AssetKind.Pack), anims = Files(AssetKind.Animation);
			if (skeletons.Count == 0 || packs.Count == 0 || anims.Count == 0)
				throw new InvalidDataException("no skeleton / pack / animation (probably not an animated actor)");

			ActorSource source = ActorSource.FromFiles(skeletons[0], packs, anims);
			source.Name = ActorSource.Stem(template);

			List<string> textures = Files(AssetKind.Texture);
			foreach (BankSource bank in source.Banks.Where(b => b.TextureFile == null))
				bank.TextureFile = textures.FirstOrDefault(t =>
					ActorSource.Stem(t).StartsWith(ActorSource.Stem(bank.PbkFile), StringComparison.OrdinalIgnoreCase));

			return source;
		}
	}
}
