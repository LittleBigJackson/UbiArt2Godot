using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UbiArtExplorer.Scenes;

namespace UbiArt2Godot
{
	/// <summary>One texture bank of an actor: the PBK and the atlas it samples.</summary>
	public sealed class BankSource
	{
		public uint TemplateBankId;          // id the actor template gives the bank (0 = loose files)
		public string PbkFile = "";
		public string? TextureFile;          // null = not found, pick one in the UI
		public string Label = "";
	}

	public sealed class AnimSource
	{
		public string Name = "";
		public string File = "";
		public bool IsDefault;
	}

	/// <summary>
	/// Everything needed to bake one actor, resolved to files on disk. Built either from an actor
	/// template (.tpl.ckd, Rayman Legends layout) or from loose skeleton / PBK / ANM files (Origins,
	/// Jungle Run, or Legends without its template).
	/// </summary>
	public sealed class ActorSource
	{
		public string Name = "actor";
		public bool FromTemplate;
		public string SkeletonFile = "";
		public List<BankSource> Banks = new();
		public List<AnimSource> Animations = new();
		public List<string> Notes = new();

		static readonly string[] TextureSuffixes =
			{ ".png", ".tga.ckd", ".png.ckd", ".dds.ckd", "_tga.ckd", "_png.ckd", ".tga", ".dds" };

		// ---- builders

		public static ActorSource FromActorTemplate(AssetIndex index, string tplFile)
		{
			ActorTemplateInfo info = ActorTemplateReader.Read(File.ReadAllBytes(tplFile))
				?? throw new InvalidDataException("This template has no animation component (skeleton / banks).");

			var src = new ActorSource { Name = Stem(tplFile), FromTemplate = true };

			var (skeleton, _) = index.Resolve(info.Skeleton);
			if (skeleton == null) throw new FileNotFoundException("Skeleton not found: " + info.Skeleton);
			src.SkeletonFile = skeleton;

			foreach (ActorBankInfo bank in info.Banks)
			{
				var (pbk, _) = index.Resolve(bank.Pbk);
				if (pbk == null) { src.Notes.Add("pbk missing: " + bank.Pbk); continue; }

				string? texture = null;
				foreach (string path in bank.Textures)
				{
					var (file, _) = index.Resolve(path);
					if (file != null) { texture = file; break; }
				}

				if (texture == null) src.Notes.Add("no texture found for " + bank.Pbk);

				src.Banks.Add(new BankSource
				{
					TemplateBankId = bank.Id,
					PbkFile = pbk,
					TextureFile = texture,
					Label = Path.GetFileName(bank.Pbk)
				});
			}

			string? preferred = info.DefaultAnimationPath;
			int missing = 0;

			foreach (var (_, path) in info.Animations)
			{
				var (file, _) = index.Resolve(path);
				if (file == null) { missing++; continue; }

				src.Animations.Add(new AnimSource { Name = Stem(path), File = file, IsDefault = path == preferred });
			}

			if (missing > 0) src.Notes.Add(missing + " animation file(s) listed by the template were not found");
			src.Finish();
			return src;
		}

		public static ActorSource FromFiles(string skeleton, IEnumerable<string> pbks, IEnumerable<string> anms)
		{
			var src = new ActorSource { Name = Stem(skeleton), SkeletonFile = skeleton };

			foreach (string pbk in pbks)
			{
				src.Banks.Add(new BankSource
				{
					PbkFile = pbk,
					TextureFile = FindTextureNextTo(pbk),
					Label = Path.GetFileName(pbk)
				});
			}

			foreach (string anm in anms)
				src.Animations.Add(new AnimSource { Name = Stem(anm), File = anm });

			foreach (BankSource bank in src.Banks.Where(b => b.TextureFile == null))
				src.Notes.Add("no texture found next to " + bank.Label + " (pick one)");

			src.Finish();
			return src;
		}

		// ---- one-folder mode: everything is found by looking at the file names

		/// <summary>What a folder (and its sub-folders) holds, sorted by file kind.</summary>
		public sealed class FolderScan
		{
			public string Folder = "";
			public List<string> Skeletons = new();
			public List<string> Packs = new();
			public List<string> Animations = new();
			public Dictionary<string, string> Textures = new(StringComparer.OrdinalIgnoreCase);   // stem -> file
		}

		public static FolderScan Scan(string folder)
		{
			var scan = new FolderScan { Folder = folder };
			var priority = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };

			foreach (string file in Directory.EnumerateFiles(folder, "*", options))
			{
				string n = Path.GetFileName(file).ToLowerInvariant();

				if (n.Contains(".skl") || n.EndsWith("_skl.ckd")) scan.Skeletons.Add(file);
				else if (n.Contains(".pbk") || n.EndsWith("_pbk.ckd")) scan.Packs.Add(file);
				else if (n.Contains(".anm") || n.EndsWith("_anm.ckd")) scan.Animations.Add(file);
				else
				{
					int rank = Array.FindIndex(TextureSuffixes, suffix => n.EndsWith(suffix));
					if (rank < 0) continue;

					string stem = Stem(file);
					if (!priority.TryGetValue(stem, out int best) || rank < best)
					{
						priority[stem] = rank;
						scan.Textures[stem] = file;
					}
				}
			}

			scan.Skeletons.Sort(StringComparer.OrdinalIgnoreCase);
			scan.Packs.Sort(StringComparer.OrdinalIgnoreCase);
			scan.Animations.Sort(StringComparer.OrdinalIgnoreCase);
			return scan;
		}

		public static ActorSource FromScan(FolderScan scan, string skeleton)
		{
			var src = new ActorSource { Name = Sanitize(Path.GetFileName(scan.Folder.TrimEnd('/', '\\'))), SkeletonFile = skeleton };

			foreach (string pbk in scan.Packs)
			{
				string stem = Stem(pbk);
				string? texture = scan.Textures.TryGetValue(stem, out string? exact) ? exact : null;

				// partial name match (rayman_pack_001 / rayman_pack_001_diffuse), then "the folder has only one texture"
				texture ??= scan.Textures
					.Where(t => t.Key.StartsWith(stem, StringComparison.OrdinalIgnoreCase) || stem.StartsWith(t.Key, StringComparison.OrdinalIgnoreCase))
					.OrderByDescending(t => t.Key.Length).Select(t => t.Value).FirstOrDefault();
				if (texture == null && scan.Textures.Count == 1) texture = scan.Textures.Values.First();

				src.Banks.Add(new BankSource { PbkFile = pbk, TextureFile = texture, Label = Path.GetFileName(pbk) });
			}

			foreach (string anm in scan.Animations)
				src.Animations.Add(new AnimSource { Name = Stem(anm), File = anm });

			src.Finish();
			return src;
		}

		// ---- helpers

		void Finish()
		{
			// unique animation names (two folders can hold a "stand")
			var seen = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
			foreach (AnimSource a in Animations)
			{
				a.Name = Sanitize(a.Name);
				if (seen.TryGetValue(a.Name, out int n)) { seen[a.Name] = n + 1; a.Name += "_" + (n + 1); }
				else seen[a.Name] = 1;
			}

			// the template's own default if it names one, else the most rest-like animation
			if (Animations.Count > 0 && !Animations.Any(a => a.IsDefault))
				Animations.OrderBy(a => RestPoseScore(a.Name)).First().IsDefault = true;
		}

		public string DefaultAnimation => Animations.FirstOrDefault(a => a.IsDefault)?.Name ?? "";

		/// <summary>Lower = closer to a neutral pose (same ranking the explorer uses for its previews).</summary>
		public static int RestPoseScore(string name)
		{
			string stem = name.ToLowerInvariant();
			string[] unwanted = { "uturn", "turn", "to_", "_to", "hit", "appear", "attack", "death", "dead", "die",
				"laugh", "stun", "run", "walk", "jump", "fall", "sucked", "dialog", "cine", "torture" };
			bool bad = unwanted.Any(stem.Contains);

			if (stem == "stand" || stem == "idle") return 0;
			if (!bad && (stem.EndsWith("_stand") || stem.EndsWith("_idle"))) return 1;
			if (!bad && (stem.Contains("stand") || stem.Contains("idle"))) return 2;
			if (stem.Contains("stand") || stem.Contains("idle")) return 3;
			if (stem.Contains("loop")) return 4;
			return 5;
		}

		/// <summary>"rayman_a1.pbk.ckd" / "rayman_a1_pbk.ckd" / "x/y/stand.anm" -> "rayman_a1" / "stand".</summary>
		public static string Stem(string file)
		{
			string n = Path.GetFileName(file.Replace('\\', '/'));
			int dot = n.IndexOf('.');
			if (dot > 0) n = n[..dot];

			foreach (string suffix in new[] { "_pbk", "_skl", "_anm", "_tpl", "_tga", "_png", "_dds", "_isc", "_frz", "_fcg", "_tsc" })
				if (n.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) { n = n[..^suffix.Length]; break; }

			return n;
		}

		public static string Sanitize(string name)
		{
			var chars = name.Select(c => char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_').ToArray();
			string s = new string(chars);
			return s.Length == 0 ? "unnamed" : s;
		}

		public static string? FindTextureNextTo(string pbkFile)
		{
			string stem = Stem(pbkFile);
			string? dir = Path.GetDirectoryName(pbkFile);
			if (dir == null) return null;

			foreach (string folder in new[] { dir, Path.GetDirectoryName(dir) ?? dir })
				foreach (string suffix in TextureSuffixes)
				{
					string candidate = Path.Combine(folder, stem + suffix);
					if (File.Exists(candidate)) return candidate;
				}

			return null;
		}
	}
}
