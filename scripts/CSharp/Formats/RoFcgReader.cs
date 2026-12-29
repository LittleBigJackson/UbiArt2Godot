using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace UbiArtExplorer.Scenes
{
	/// <summary>One texture slot of an Origins / Jungle Run frieze config (.fcg).</summary>
	public sealed class RoFcgTexture
	{
		public string Texture = "";    // "" = the slot has no texture of its own
		public string Material = "";   // e.g. gamematerial/ground_grass.gmt
		public string Name = "";       // "remplissage" (fill), texZoneTop / Bottom / Left / Right, or "" (level-design overlay)

		public bool IsFill => Name == "remplissage";

		/// <summary>File name without folder and extension, lower case.</summary>
		public string Stem
		{
			get
			{
				string t = Texture.Replace('\\', '/');
				t = t.Substring(t.LastIndexOf('/') + 1);
				int dot = t.LastIndexOf('.');
				return (dot < 0 ? t : t.Substring(0, dot)).ToLowerInvariant();
			}
		}
	}

	/// <summary>
	/// The texture slots of an Origins / Jungle Run frieze config. Layout, verified on one file
	/// (world/1_jungleworld/background/freize/mosscave/ld_ground_1m_col_00m50.fcg, version 75, big-endian):
	///
	///   u32 version
	///   u32 n, n * u32         (17 x 5 in the sample)
	///   u32 n, n * u32         (4, 3, 2, 1 in the sample)
	///   u32 slotCount
	///   slotCount * {
	///     wide string texture    u32 character count + UTF-16BE (count 0 = none)
	///     64 bytes               16 floats, all 0 in the sample
	///     Path material          u32 len + folder, u32 len + file, u32 id    (ASCII, no flags word)
	///     wide string name
	///     158 bytes              fixed-size slot settings (not decoded)
	///   }
	///   ... frieze settings (not decoded here; the strip size is found by RoIscReader.TryReadConfigSize)
	///
	/// Everything is validated while reading, so a file with another layout comes back as null
	/// and the caller falls back to scanning for texture names.
	/// </summary>
	public sealed class RoFcg
	{
		public uint Version;
		public List<RoFcgTexture> Textures = new();
		public int End;   // byte offset after the last slot

		/// <summary>The texture the editor draws on a level-design frieze (ground_01m00_col_00m50_ld.png), if the config has one.</summary>
		public string? LevelDesignTexture =>
			Textures.FirstOrDefault(t => t.Texture.Length > 0 && t.Stem.EndsWith("_ld"))?.Texture;

		public string? FillTexture =>
			Textures.FirstOrDefault(t => t.IsFill && t.Texture.Length > 0)?.Texture;

		public static RoFcg? Read(byte[] d)
		{
			try
			{
				var cfg = new RoFcg { Version = U(d, 0) };
				int p = 4;

				p = SkipArray(d, p);
				p = SkipArray(d, p);

				uint count = U(d, p);
				p += 4;
				if (count == 0 || count > 64) return null;

				for (uint i = 0; i < count; i++)
				{
					var slot = new RoFcgTexture { Texture = Wide(d, ref p) };

					if (slot.Texture.Length > 0 &&
						!slot.Texture.EndsWith(".png", StringComparison.OrdinalIgnoreCase) &&
						!slot.Texture.EndsWith(".tga", StringComparison.OrdinalIgnoreCase))
						return null;

					Need(d, p, 64);
					p += 64;

					string folder = Ascii(d, ref p);
					string file = Ascii(d, ref p);
					Need(d, p, 4);
					p += 4;   // string id

					slot.Material = folder + file;
					if (!slot.Material.EndsWith(".gmt", StringComparison.OrdinalIgnoreCase)) return null;

					slot.Name = Wide(d, ref p);

					Need(d, p, 158);
					p += 158;

					cfg.Textures.Add(slot);
				}

				cfg.End = p;
				return cfg;
			}
			catch (Exception)
			{
				return null;
			}
		}

		static int SkipArray(byte[] d, int p)
		{
			uint n = U(d, p);
			if (n > 4096) throw new FormatException();
			Need(d, p + 4, (int)n * 4);
			return p + 4 + (int)n * 4;
		}

		static void Need(byte[] d, int p, int count)
		{
			if (p < 0 || count < 0 || (long)p + count > d.Length) throw new FormatException();
		}

		static string Wide(byte[] d, ref int p)
		{
			uint n = U(d, p);
			if (n > 400) throw new FormatException();
			Need(d, p + 4, (int)n * 2);

			var sb = new StringBuilder((int)n);
			for (int i = 0; i < n; i++)
			{
				byte hi = d[p + 4 + 2 * i], lo = d[p + 5 + 2 * i];
				if (hi != 0 || lo < 32 || lo > 126) throw new FormatException();
				sb.Append((char)lo);
			}

			p += 4 + 2 * (int)n;
			return sb.ToString();
		}

		static string Ascii(byte[] d, ref int p)
		{
			uint n = U(d, p);
			if (n > 400) throw new FormatException();
			Need(d, p + 4, (int)n);

			for (int i = 0; i < n; i++)
			{
				byte c = d[p + 4 + i];
				if (c < 32 || c > 126) throw new FormatException();
			}

			string s = Encoding.ASCII.GetString(d, p + 4, (int)n);
			p += 4 + (int)n;
			return s;
		}

		static uint U(byte[] d, int p)
		{
			Need(d, p, 4);
			return BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(p, 4));
		}
	}
}
