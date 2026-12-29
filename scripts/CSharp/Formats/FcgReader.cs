using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace UbiArt2Godot
{
	/// <summary>One texture slot of a frieze config.</summary>
	public sealed class FcgSlot
	{
		public string Name = "";           // Origins: "texZoneTop"...; Legends: empty
		public string Texture = "";        // diffuse texture path, empty = collision-only slot
		public string GameMaterial = "";
		public string Shader = "";         // Legends only
	}

	/// <summary>The parts of a .fcg.ckd a converter needs. Sizes are in UbiArt units.</summary>
	public sealed class FcgConfig
	{
		public bool Origins;
		public float Height = 1f;          // thickness of the strip
		public float Width = 1f;           // length of one texture repeat
		public float VisualOffset;
		public uint Method;
		public bool FlipU, FlipV;
		public bool RatioFixed;
		public bool BuildCollision;
		public float CollisionOffset;
		public string GameMaterial = "";
		public List<FcgSlot> Slots = new();
		public List<int> SlotBySlope = new();   // index into Slots, -1 = none
		public List<int> SlotByZone = new();
		public int FillSlot = -1;
		public float FillScaleX = 1f, FillScaleY = 1f;
		public List<string> Warnings = new();

		/// <summary>The textured slot the slopes use most, else the first textured one. -1 = no texture at all.</summary>
		public int DefaultEdgeSlot()
		{
			int best = SlotBySlope
				.Where(i => i >= 0 && i < Slots.Count && Slots[i].Texture.Length > 0)
				.GroupBy(i => i).OrderByDescending(g => g.Count()).Select(g => g.Key)
				.DefaultIfEmpty(-1).First();
			return best >= 0 ? best : Slots.FindIndex(s => s.Texture.Length > 0);
		}

		public bool Walkable => BuildCollision || GameMaterial.Length > 0 || Slots.Any(s => s.GameMaterial.Length > 0);
	}

	/// <summary>
	/// Reads frieze configs of both layouts, following Ubi-Canvas (FriseConfig for Legends, FriseConfigOrigins).
	/// Checked against one file of each: jungle grass_blur (Legends) and ground01_grassrock (Origins, version 75).
	/// </summary>
	public static class FcgReader
	{
		const uint LegendsCrc = 0xFEEFD98D;

		public static FcgConfig Read(byte[] data)
		{
			if (data.Length < 64) throw new InvalidDataException("Too short to be a frieze config.");
			bool legends = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8, 4)) == LegendsCrc;
			return legends ? ReadLegends(data) : ReadOrigins(data);
		}

		// ---- Rayman Origins / Jungle Run -------------------------------------------------

		static FcgConfig ReadOrigins(byte[] data)
		{
			var r = new Reader(data);
			var cfg = new FcgConfig { Origins = true };

			uint version = r.U32();
			if (version == 0 || version > 200) throw new InvalidDataException("Not a frieze config (version " + version + ").");

			cfg.SlotBySlope = r.IntList();
			cfg.SlotByZone = r.IntList();

			int count = r.Count(64);
			for (int i = 0; i < count; i++)
			{
				var slot = new FcgSlot { Texture = r.Wide() };
				r.Wide(); r.Wide();                 // two more texture names
				r.Skip(5 * 4 + 3 * 4 + 4);          // floats, ints, colour
				r.Skip(2 * 8 + 4);                  // two vectors, one float
				slot.GameMaterial = r.PathOrigins();
				slot.Name = r.Wide();
				r.Skip(4);                          // second colour
				r.Skip(2 * 48);                     // two collision blocks
				r.Skip(8 + 4 + 2);                  // UV scroll, scroll angle, alphaBorder, alphaUp
				r.Skip(11 * 4);
				cfg.Slots.Add(slot);
			}

			r.Skip(4);
			cfg.GameMaterial = r.PathOrigins();
			r.PathOrigins(); r.PathOrigins();       // extremity materials
			r.Skip(4);                              // region id
			cfg.FlipU = false;
			r.Skip(4 + 4 + 4 + 4);                  // flip flag, corner factor, unknown, string id
			r.Str();                                // config name (8-bit, unlike the texture names)
			r.Skip(4);                              // config id
			r.Skip(6 * 4);                          // int, float, int, float, float, int
			r.Skip(3 * 4);                          // 0.75, pi/4, corner factor
			cfg.Height = r.F32();
			cfg.Width = r.F32();
			cfg.Method = r.U32();
			r.Skip(4 * 4);                          // snap, snapUv, flexibility, wall angle
			cfg.FlipU = r.U32() != 0;
			cfg.FlipV = r.U32() != 0;
			cfg.RatioFixed = r.U32() != 0;
			r.Skip(4 * 4);                          // smooth factor, scale, density, unknown
			cfg.CollisionOffset = r.F32();          // first field of the collision block
			// nothing after this is needed

			Sanitize(cfg);
			return cfg;
		}

		// ---- Rayman Legends --------------------------------------------------------------

		static FcgConfig ReadLegends(byte[] data)
		{
			var r = new Reader(data);
			var cfg = new FcgConfig();

			r.Skip(16);                             // version, size, class CRC, sizeof
			int tags = r.Count(32);
			for (int i = 0; i < tags; i++) r.Str();
			r.Skip(12);

			cfg.GameMaterial = r.PathLegends();
			r.PathLegends(); r.PathLegends();       // extremity materials
			cfg.VisualOffset = r.F32();
			r.Skip(4 + 4 + 4);                      // region id, flip flag, corner factor
			cfg.Height = r.F32();
			cfg.Width = r.F32();
			cfg.Method = r.U32();
			r.Skip(4 * 4);                          // snap, snapUv, flexibility, wall angle
			cfg.FlipU = r.U32() != 0;
			cfg.FlipV = r.U32() != 0;
			cfg.RatioFixed = r.U32() != 0;
			r.Skip(3 * 4);                          // smooth factor, scale, density

			// nested structs start with their sizeof
			r.Skip(4);                              // collision
			cfg.BuildCollision = r.U32() != 0;
			cfg.CollisionOffset = r.F32();
			r.Skip(2 * 8 + 4 + 4 + 4 + 4 + 4);

			r.Skip(4);                              // fill
			r.Skip(3 * 4);                          // smooth factor, offset, angle
			cfg.FillScaleX = r.F32();
			cfg.FillScaleY = r.F32();
			r.Skip(3 * 4);                          // texture id, zExtrude, isSmooth
			cfg.FillSlot = (int)r.U32();

			r.Skip(6 * 4);                          // zExtrude values
			r.Skip(8 * 4);                          // patch values, extremity scale, self-illum colour

			int count = r.Count(64);
			for (int i = 0; i < count; i++)
			{
				var slot = new FcgSlot();
				r.Skip(3 * 4);                      // sizeof: config, material, texture set
				slot.Texture = r.PathLegends();     // diffuse
				for (int t = 1; t < 7; t++) r.PathLegends();
				slot.Shader = r.PathLegends();
				r.Skip(4 + 2 * 4 + 4 * 4);          // material params, stencil / depth / alpha
				r.Skip(4);                          // friendly name id
				slot.GameMaterial = r.PathLegends();
				r.Skip(4 + 4);                      // colour, filling offset
				r.Skip(4 + 4 + 4 + 2 * 8 + 2 * 4);  // texture collision
				r.Skip(8 + 4 + 4 + 8 + 8 + 4 + 2);  // UV scroll data, alphaBorder, alphaUp
				cfg.Slots.Add(slot);
			}

			// the slope tables sit at the very end; losing them only affects the default texture choice
			try { ReadLegendsTail(r, cfg); }
			catch (Exception e) when (e is InvalidDataException or ArgumentException)
			{
				cfg.SlotBySlope.Clear();
				cfg.SlotByZone.Clear();
				cfg.Warnings.Add("slope tables not read (" + e.Message + ")");
			}

			Sanitize(cfg);
			return cfg;
		}

		static void ReadLegendsTail(Reader r, FcgConfig cfg)
		{
			r.Skip(4 + 11 * 4);                     // vertex animation
			r.Skip(4);                              // fluid sizeof
			r.Skip(9 * 4 + 4);                      // elasticity .. polyline multiplier
			r.Skip(3 * 4 + 2 * 4 + 5 * 4);          // enter / leave / distance, levels, deltas
			r.Skip(2 * 5 * 4);                      // perpendicular back / front
			r.Skip(6 * 4 + 2 * 4 + 4);              // weights, side / layer counts, blend
			r.PathLegends();                        // fx actor
			int layers = r.Count(32);
			for (int i = 0; i < layers; i++)
			{
				r.Skip(4 + 4 + 16 + 4);             // sizeof, erosion, colour, threshold
				r.PathLegends(); r.PathLegends();
				r.Skip(4 * 4);
			}

			r.Skip(5 * 4);                          // skew, dig shape x2, extremity switch and offset
			r.Skip(2 * 4);                          // idTexSwitch, cooked
			cfg.SlotBySlope = r.IntList();
			cfg.SlotByZone = r.IntList();
		}

		static void Sanitize(FcgConfig cfg)
		{
			static float Size(float v, float fallback) => float.IsFinite(v) && v > 0.01f && v < 1000f ? v : fallback;
			static float Offset(float v) => float.IsFinite(v) && Math.Abs(v) < 100f ? v : 0f;   // FLT_MAX = unset

			if (Size(cfg.Height, 0f) == 0f || Size(cfg.Width, 0f) == 0f) cfg.Warnings.Add("strip size looks wrong, using 1 unit");
			cfg.Height = Size(cfg.Height, 1f);
			cfg.Width = Size(cfg.Width, 1f);
			cfg.FillScaleX = Size(cfg.FillScaleX, 1f);
			cfg.FillScaleY = Size(cfg.FillScaleY, 1f);
			cfg.VisualOffset = Offset(cfg.VisualOffset);
			cfg.CollisionOffset = Offset(cfg.CollisionOffset);
			if (cfg.FillSlot < 0 || cfg.FillSlot >= cfg.Slots.Count) cfg.FillSlot = -1;
		}

		sealed class Reader
		{
			readonly byte[] _d;
			int _p;

			public Reader(byte[] d) { _d = d; }

			void Need(int n)
			{
				if (n < 0 || _p + n > _d.Length) throw new InvalidDataException("unexpected end at offset " + _p);
			}

			public void Skip(int n) { Need(n); _p += n; }

			public uint U32()
			{
				Need(4);
				uint v = BinaryPrimitives.ReadUInt32BigEndian(_d.AsSpan(_p, 4));
				_p += 4;
				return v;
			}

			public float F32() => BitConverter.Int32BitsToSingle((int)U32());

			public int Count(int max)
			{
				uint n = U32();
				if (n > max) throw new InvalidDataException("implausible count " + n + " at offset " + (_p - 4));
				return (int)n;
			}

			public List<int> IntList()
			{
				int n = Count(64);
				var list = new List<int>(n);
				for (int i = 0; i < n; i++) list.Add((int)U32());
				return list;
			}

			public string Str()
			{
				int n = Count(400);
				Need(n);
				string s = Encoding.ASCII.GetString(_d, _p, n);
				_p += n;
				return s;
			}

			public string Wide()
			{
				int n = Count(400);
				Need(n * 2);
				string s = Encoding.BigEndianUnicode.GetString(_d, _p, n * 2);
				_p += n * 2;
				return s;
			}

			public string PathOrigins() { string s = Str() + Str(); Skip(4); return s; }
			public string PathLegends() { string s = Str() + Str(); Skip(8); return s; }
		}
	}
}
