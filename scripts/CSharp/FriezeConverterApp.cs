using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UbiArt2Godot;
using UbiArtExplorer.Scenes;

// UbiArt2Godot, frieze converter:
//   1. "Choose frieze config..." picks a .fcg.ckd. The game data folder is guessed from where it lives.
//   2. Its textures are loaded and a sample frieze is shown.
//   3. "Save as Godot scene" writes a frieze whose "Spline" child can be edited in the Godot editor.
public partial class FriezeConverterApp : Control
{
	// ---- state
	readonly AssetIndex _index = new();
	string _root = "", _file = "";
	bool _indexed, _rootManual, _busy, _filling;
	FcgConfig? _config;
	readonly Dictionary<int, Texture2D> _textures = new();   // slot -> texture
	const int PickedSlot = 1000;                             // texture chosen by hand

	// ---- UI
	Label _fileLabel = null!, _rootLabel = null!, _summary = null!, _status = null!;
	Button _chooseButton = null!, _saveButton = null!;
	OptionButton _edge = null!, _fill = null!, _layout = null!, _shape = null!, _format = null!;
	CheckBox _collision = null!;
	SpinBox _height = null!, _width = null!, _scale = null!, _variant = null!;
	LineEdit _outEdit = null!, _nameEdit = null!;
	SubViewportContainer _viewportBox = null!;
	Node2D _stage = null!;
	Camera2D _camera = null!;
	Node2D? _preview;
	RichTextLabel _log = null!;
	bool _dragging;

	public override void _Ready()
	{
		SetAnchorsPreset(LayoutPreset.FullRect);

		var margin = new MarginContainer();
		margin.SetAnchorsPreset(LayoutPreset.FullRect);
		foreach (string side in new[] { "left", "right", "top", "bottom" })
			margin.AddThemeConstantOverride("margin_" + side, 10);
		AddChild(margin);

		var split = new HSplitContainer();
		margin.AddChild(split);
		split.AddChild(BuildLeft());
		split.AddChild(BuildRight());

		_outEdit.Text = ProjectSettings.GlobalizePath("res://converted");
		Log("Press \"Choose frieze config...\" and pick a .fcg.ckd file.");
	}

	// =====================================================================================
	// UI
	// =====================================================================================

	Control BuildLeft()
	{
		var scroll = new ScrollContainer { CustomMinimumSize = new Vector2(380, 0), HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled };
		var column = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		column.AddThemeConstantOverride("separation", 10);
		scroll.AddChild(column);

		column.AddChild(Btn("< Actor converter", () => GetTree().ChangeSceneToFile("res://scenes/UbiArt2Godot.tscn")));
		column.AddChild(Btn("< Scene converter", () => GetTree().ChangeSceneToFile("res://scenes/UbiArt2GodotScenes.tscn")));

		_chooseButton = Btn("Choose frieze config (.fcg.ckd)...", () =>
			ShowDialog("Choose a frieze config", DisplayServer.FileDialogMode.OpenFile,
				new[] { "*.ckd,*.fcg;Frieze configs (.fcg.ckd)", "*.*;All files" }, p => _ = LoadAsync(p)));
		_chooseButton.CustomMinimumSize = new Vector2(0, 44);
		column.AddChild(_chooseButton);

		_fileLabel = Wrapped("No config loaded");
		_rootLabel = Wrapped("");
		_summary = Wrapped("");
		column.AddChild(_fileLabel);
		column.AddChild(_rootLabel);
		column.AddChild(Btn("Change game data folder...", () =>
			PickFolder(p => { _root = p; _rootManual = true; _indexed = false; UpdateRootLabel(); if (_file.Length > 0) _ = LoadAsync(_file); })));
		column.AddChild(_summary);

		_edge = Options();
		_fill = Options();
		_layout = Options("Auto", "Whole texture", "Body (top half) + end caps", "Stacked strips (use one)");
		_variant = Spin(1, 16, 1, 1);
		_shape = Options("Open strip", "Closed outline");
		_height = Spin(0.05, 1000, 0.05, 1);
		_width = Spin(0.05, 1000, 0.05, 1);
		_scale = Spin(1, 1024, 1, 64);
		_collision = new CheckBox { Text = "Add collision along the spline" };
		_collision.Toggled += _ => RebuildPreview();

		column.AddChild(Labeled("Edge texture", _edge));
		column.AddChild(Btn("Choose edge texture file...", ChooseTexture));
		column.AddChild(Labeled("Fill texture", _fill));
		column.AddChild(Labeled("Texture layout", _layout));
		column.AddChild(Labeled("Strip variant", _variant));
		column.AddChild(Labeled("Shape", _shape));
		column.AddChild(Labeled("Strip height (units)", _height));
		column.AddChild(Labeled("Repeat length (units)", _width));
		column.AddChild(Labeled("Pixels per unit", _scale));
		column.AddChild(_collision);

		_outEdit = new LineEdit { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		column.AddChild(Labeled("Save to", Row(_outEdit, Btn("...", () => PickFolder(p => _outEdit.Text = p)))));
		_nameEdit = new LineEdit { PlaceholderText = "default: config file name" };
		column.AddChild(Labeled("Scene name", _nameEdit));
		_format = new OptionButton();
		_format.AddItem("Binary scene (.scn)"); _format.AddItem("Text scene (.tscn)");
		column.AddChild(Labeled("Format", _format));

		_saveButton = Btn("Save as Godot scene", Save);
		_saveButton.CustomMinimumSize = new Vector2(0, 44);
		_saveButton.Disabled = true;
		column.AddChild(_saveButton);

		_status = Wrapped("");
		column.AddChild(_status);
		return scroll;
	}

	Control BuildRight()
	{
		var vsplit = new VSplitContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };

		var preview = new VBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
		vsplit.AddChild(preview);

		var bar = new HBoxContainer();
		bar.AddChild(Btn("Fit", FitCamera));
		bar.AddChild(new Label { Text = "Wheel = zoom, drag = pan" });
		preview.AddChild(bar);

		_viewportBox = new SubViewportContainer
		{
			Stretch = true,
			SizeFlagsVertical = SizeFlags.ExpandFill,
			SizeFlagsHorizontal = SizeFlags.ExpandFill,
			CustomMinimumSize = new Vector2(300, 300)
		};
		_viewportBox.GuiInput += OnPreviewInput;
		preview.AddChild(_viewportBox);

		var viewport = new SubViewport { TransparentBg = false, HandleInputLocally = false };
		_viewportBox.AddChild(viewport);
		viewport.AddChild(new ColorRect { Color = new Color(0.16f, 0.16f, 0.18f), Position = new Vector2(-200000, -200000), Size = new Vector2(400000, 400000), ZIndex = -4096 });
		_stage = new Node2D();
		viewport.AddChild(_stage);
		_camera = new Camera2D();
		viewport.AddChild(_camera);

		_log = new RichTextLabel { ScrollFollowing = true, SelectionEnabled = true, CustomMinimumSize = new Vector2(0, 120), SizeFlagsVertical = SizeFlags.ExpandFill };
		vsplit.AddChild(_log);
		return vsplit;
	}

	static Button Btn(string text, Action pressed)
	{
		var b = new Button { Text = text };
		b.Pressed += pressed;
		return b;
	}

	static Label Wrapped(string text) => new() { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };

	static HBoxContainer Row(params Control[] children)
	{
		var row = new HBoxContainer();
		foreach (Control c in children) row.AddChild(c);
		return row;
	}

	static HBoxContainer Labeled(string text, Control control)
	{
		var row = new HBoxContainer();
		row.AddChild(new Label { Text = text, CustomMinimumSize = new Vector2(150, 0) });
		control.SizeFlagsHorizontal = SizeFlags.ExpandFill;
		row.AddChild(control);
		return row;
	}

	OptionButton Options(params string[] items)
	{
		var o = new OptionButton { ClipText = true };
		foreach (string item in items) o.AddItem(item);
		o.ItemSelected += _ => RebuildPreview();
		return o;
	}

	SpinBox Spin(double min, double max, double step, double value)
	{
		var s = new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = value };
		s.ValueChanged += _ => RebuildPreview();
		return s;
	}

	void Log(string message)
	{
		GD.Print(message);
		if (_log != null && IsInstanceValid(_log)) _log.AppendText(message + "\n");
	}

	// =====================================================================================
	// File dialogs
	// =====================================================================================

	void PickFolder(Action<string> done) => ShowDialog("Choose a folder", DisplayServer.FileDialogMode.OpenDir, new[] { "*.*;All files" }, done);

	void ShowDialog(string title, DisplayServer.FileDialogMode mode, string[] filters, Action<string> done)
	{
		if (!DisplayServer.HasFeature(DisplayServer.Feature.NativeDialogFile))
		{
			Log("Native file dialogs are not supported on this platform.");
			return;
		}

		Error result = DisplayServer.FileDialogShow(title, "", "", false, mode, filters,
			Callable.From<bool, string[], int>((ok, paths, _) =>
			{
				if (!ok || paths == null || paths.Length == 0) return;
				string first = paths[0];
				Callable.From(() => done(first)).CallDeferred();
			}),
			GetWindow().GetWindowId());

		if (result != Error.Ok) Log("Could not open the file dialog: " + result);
	}

	// =====================================================================================
	// Loading
	// =====================================================================================

	static string GuessRoot(string file)
	{
		string? start = Path.GetDirectoryName(file);

		for (string? dir = start; !string.IsNullOrEmpty(dir); dir = Path.GetDirectoryName(dir))
			if (Directory.Exists(Path.Combine(dir, "world")) || Directory.Exists(Path.Combine(dir, "enginedata")))
				return dir;

		return start ?? "";
	}

	void UpdateRootLabel() =>
		_rootLabel.Text = _root.Length == 0 ? "Game data folder: (none)" : "Game data folder: " + _root + (_indexed ? " (" + _index.FileCount + " files)" : "");

	static Texture2D? LoadTexture(string file) =>
		file.EndsWith(".ckd", StringComparison.OrdinalIgnoreCase) ? SceneTextureLoader.Load(file) : ActorBaker.LoadTexture(file);

	async Task LoadAsync(string file)
	{
		if (_busy) return;
		_busy = true;
		_chooseButton.Disabled = true;
		_saveButton.Disabled = true;
		_config = null;
		_textures.Clear();
		ClearPreview();
		_file = file;
		_fileLabel.Text = file;
		_summary.Text = "";

		try
		{
			FcgConfig config = FcgReader.Read(File.ReadAllBytes(file));

			if (_root.Length == 0 || (!_rootManual && !file.StartsWith(_root, StringComparison.OrdinalIgnoreCase))) { _root = GuessRoot(file); _indexed = false; }

			if (!_indexed && Directory.Exists(_root))
			{
				_status.Text = "Indexing " + _root + "...";
				await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
				string root = _root;
				await Task.Run(() => _index.Build(root));
				_indexed = true;
			}
			UpdateRootLabel();

			for (int i = 0; i < config.Slots.Count; i++)
			{
				string path = config.Slots[i].Texture;
				if (path.Length == 0) continue;
				string? found = _indexed ? _index.Resolve(path).Path : null;
				Texture2D? texture = found == null ? null : LoadTexture(found);
				if (texture == null) Log("Texture not found: " + path);
				else _textures[i] = texture;
			}

			foreach (string w in config.Warnings) Log("Note: " + w);

			_config = config;
			_summary.Text = (config.Origins ? "Origins / Jungle Run" : "Rayman Legends") + " config: " +
				config.Slots.Count + " texture slot(s), height " + config.Height.ToString("0.##") + ", repeat " + config.Width.ToString("0.##") +
				", method " + config.Method + ".";
			FillControls(config);
			_status.Text = _textures.Count > 0 ? "Ready. Check the preview, then save."
				: "No texture found. Change the game data folder or choose a texture file.";
			RebuildPreview();   // may replace the status with the strip variant in use
			FitCamera();
		}
		catch (Exception e) { _status.Text = "Failed: " + e.Message; Log("Load failed: " + e); }
		finally
		{
			_busy = false;
			_chooseButton.Disabled = false;
			_saveButton.Disabled = _config == null;
		}
	}

	void FillControls(FcgConfig config)
	{
		_filling = true;
		_edge.Clear();
		_fill.Clear();
		_edge.AddItem("(none)", 0);
		_fill.AddItem("(none)", 0);

		foreach (int slot in _textures.Keys.OrderBy(i => i))
		{
			FcgSlot s = config.Slots[slot];
			string label = slot + ": " + Path.GetFileName(s.Texture) + (s.Name.Length > 0 ? " (" + s.Name + ")" : "");
			_edge.AddItem(label, slot + 1);       // id = slot + 1
			_fill.AddItem(label, slot + 1);
		}

		Select(_edge, config.DefaultEdgeSlot() + 1);
		Select(_fill, config.FillSlot + 1);
		if (_edge.Selected <= 0 && _edge.ItemCount > 1) _edge.Select(1);

		_height.Value = config.Height;
		_width.Value = config.Width;
		_shape.Select(_fill.Selected > 0 ? 1 : 0);
		_layout.Select(0);
		_variant.Value = 1;
		_collision.ButtonPressed = config.Walkable;
		_nameEdit.Text = "";
		_filling = false;
	}

	static void Select(OptionButton button, int id)
	{
		int index = button.GetItemIndex(id);
		button.Select(index >= 0 ? index : 0);
	}

	void ChooseTexture()
	{
		if (_config == null) return;

		ShowDialog("Edge texture", DisplayServer.FileDialogMode.OpenFile, new[] { "*.ckd,*.png,*.tga,*.dds;Textures", "*.*;All files" }, path =>
		{
			Texture2D? texture = LoadTexture(path);
			if (texture == null) { Log("Could not load " + path); return; }

			_textures[PickedSlot] = texture;
			int id = PickedSlot + 1;
			if (_edge.GetItemIndex(id) < 0) { _edge.AddItem("", id); _fill.AddItem("", id); }
			_edge.SetItemText(_edge.GetItemIndex(id), Path.GetFileName(path));
			_fill.SetItemText(_fill.GetItemIndex(id), Path.GetFileName(path));
			Select(_edge, id);
			RebuildPreview();
			FitCamera();
		});
	}

	Texture2D? Chosen(OptionButton button) =>
		button.Selected >= 0 && _textures.TryGetValue(button.GetSelectedId() - 1, out Texture2D? t) ? t : null;

	// The verified Legends layout: repeating body in the top half, two square end caps below, a transparent gap between.
	bool LooksCapped(Texture2D? texture)
	{
		if (texture == null) return false;

		Image image = texture.GetImage();
		if (image.IsCompressed()) image.Decompress();

		int w = image.GetWidth(), h = image.GetHeight();
		double wanted = _width.Value / _height.Value;
		if (Math.Abs(w / (h * 0.5) - wanted) > wanted * 0.15) return false;

		for (int x = 0; x < w; x += 2)
			if (image.GetPixel(x, h / 2).A > 0.04f) return false;
		return true;
	}

	// Origins edge atlases stack several strips from the top of the texture, each (repeat length x strip height) in
	// shape and separated by transparent rows: ground_02m00 is 512x1024 with three 512x128 strips for 8 x 2 units.
	// Returns how many there are and the height of one in pixels. Pieces further down (corners) are not used.
	(int Count, int Pixels) FindStrips(Texture2D? texture)
	{
		if (texture == null) return (0, 0);

		Image image = texture.GetImage();
		if (image.IsCompressed()) image.Decompress();

		int w = image.GetWidth(), h = image.GetHeight();
		int band = (int)Math.Round(w * _height.Value / _width.Value);
		if (band < 8 || band > h) return (0, 0);

		bool Visible(int y, float above)
		{
			for (int x = 0; x < w; x += 2)
				if (image.GetPixel(x, Math.Min(y, h - 1)).A > above) return true;
			return false;
		}

		int count = 0;
		while ((count + 1) * band <= h)
		{
			int top = count * band;
			bool separated = !Visible(top, 0.1f) && !Visible(top + band, 0.1f);
			if (!separated || !Visible(top + band / 2, 0.5f)) break;
			count++;
		}
		return (count, band);
	}

	// =====================================================================================
	// Building, preview, saving
	// =====================================================================================

	Node2D BuildFrieze(bool compact, string name)
	{
		var script = new GDScript { SourceCode = FriezeScript.Source };
		Error error = script.Reload();
		if (error != Error.Ok) throw new InvalidOperationException("The frieze script did not compile: " + error);

		var node = new Node2D();
		ulong id = node.GetInstanceId();
		node.SetScript(script);
		node = (Node2D)GodotObject.InstanceFromId(id)!;
		node.Name = name;

		Texture2D? edge = Chosen(_edge), fill = Chosen(_fill);
		bool caps = _layout.Selected == 2 || (_layout.Selected == 0 && LooksCapped(edge));
		bool closed = _shape.Selected == 1;
		float ppu = (float)_scale.Value;

		var copies = new Dictionary<Texture2D, Texture2D>();
		Texture2D Prepare(Texture2D t)
		{
			if (!compact) return t;
			if (!copies.TryGetValue(t, out Texture2D? copy)) copies[t] = copy = SceneBuilder.Compact(t);
			return copy;
		}

		if (edge != null) node.Set("edge_texture", Prepare(edge));
		if (fill != null) node.Set("fill_texture", Prepare(fill));
		node.Set("use_caps", caps);
		Rect2 body = caps ? new Rect2(0f, 0f, 1f, 0.5f) : new Rect2(0f, 0f, 1f, 1f);
		if (!caps && edge != null && (_layout.Selected == 0 || _layout.Selected == 3))
		{
			var (count, pixels) = FindStrips(edge);
			// picked by hand: cut into bands even when the transparent gaps were not found
			if (count == 0 && _layout.Selected == 3 && pixels > 0) count = Math.Max(1, edge.GetHeight() / pixels);
			if (count > 0)
			{
				int variant = Math.Clamp((int)_variant.Value - 1, 0, count - 1);
				float v = (float)pixels / edge.GetHeight();
				body = new Rect2(0f, variant * v, 1f, v);
				_status.Text = "Using strip " + (variant + 1) + " of " + count + ".";
			}
		}
		node.Set("body_region", body);
		node.Set("flip_u", _config!.FlipU);
		node.Set("flip_v", _config.FlipV);
		node.Set("pixels_per_unit", ppu);
		node.Set("strip_height", (float)_height.Value);
		node.Set("tile_length", (float)_width.Value);
		if (fill != null)
			node.Set("fill_size", fill.GetSize() / RoIscReader.PixelsPerUnit * new Vector2(_config.FillScaleX, _config.FillScaleY));
		node.Set("visual_offset", _config.VisualOffset);
		node.Set("closed", closed);
		node.Set("collision_enabled", _collision.ButtonPressed);

		// a sample shape to start from; the real one is whatever the user draws
		var curve = new Curve2D();
		float unit = Math.Max((float)_width.Value, (float)_height.Value) * ppu;
		if (closed)
		{
			foreach (var (x, y) in new[] { (-1f, -0.5f), (1f, -0.5f), (1f, 0.5f), (-1f, 0.5f), (-1f, -0.5f) })
				curve.AddPoint(new Vector2(x, y) * unit);
		}
		else
		{
			var handle = new Vector2(unit * 0.6f, 0f);
			curve.AddPoint(new Vector2(-1.5f * unit, 0f), -handle, handle);
			curve.AddPoint(new Vector2(0f, -0.25f * unit), -handle, handle);
			curve.AddPoint(new Vector2(1.5f * unit, 0f), -handle, handle);
		}

		var spline = new Path2D { Name = "Spline", Curve = curve };
		node.AddChild(spline);
		spline.Owner = node;
		return node;
	}

	void ClearPreview()
	{
		if (_preview != null) { _preview.QueueFree(); _preview = null; }
	}

	void RebuildPreview()
	{
		if (_filling || _config == null) return;
		ClearPreview();

		try
		{
			_preview = BuildFrieze(false, "Preview");
			_stage.AddChild(_preview);
		}
		catch (Exception e) { _status.Text = "Preview failed: " + e.Message; Log("Preview failed: " + e); }
	}

	void FitCamera()
	{
		Curve2D? curve = _preview?.GetNodeOrNull<Path2D>("Spline")?.Curve;
		if (curve == null || curve.PointCount == 0) return;

		Vector2[] points = curve.GetBakedPoints();
		var r = new Rect2(points[0], Vector2.Zero);
		foreach (Vector2 p in points) r = r.Expand(p);
		r = r.Grow((float)(_height.Value * _scale.Value));

		Vector2 view = _viewportBox.Size;
		float zoom = Mathf.Clamp(Mathf.Min(view.X / Mathf.Max(r.Size.X, 1f), view.Y / Mathf.Max(r.Size.Y, 1f)) * 0.9f, 0.01f, 16f);
		_camera.Position = r.GetCenter();
		_camera.Zoom = new Vector2(zoom, zoom);
	}

	void Save()
	{
		if (_busy || _config == null) return;

		string folder = _outEdit.Text.Trim();
		if (folder.Length == 0) { _status.Text = "Choose where to save."; return; }

		try
		{
			string name = ActorSource.Sanitize(_nameEdit.Text.Trim().Length > 0 ? _nameEdit.Text.Trim() : ActorSource.Stem(_file));
			bool text = _format.Selected == 1;
			string path = SceneWriter.Save(BuildFrieze(true, name), Path.Combine(folder, name, name + (text ? ".tscn" : ".scn")), text);
			_status.Text = "Saved: " + path;
			Log("Saved " + path + ". Open it in Godot and edit the points of its \"Spline\" child.");
		}
		catch (Exception e) { _status.Text = "Save failed: " + e.Message; Log("Save failed: " + e); }
	}

	void OnPreviewInput(InputEvent @event)
	{
		if (@event is InputEventMouseButton button)
		{
			if (button.ButtonIndex == MouseButton.WheelUp && button.Pressed) _camera.Zoom *= 1.15f;
			else if (button.ButtonIndex == MouseButton.WheelDown && button.Pressed) _camera.Zoom /= 1.15f;
			else if (button.ButtonIndex == MouseButton.Left || button.ButtonIndex == MouseButton.Middle) _dragging = button.Pressed;
		}
		else if (@event is InputEventMouseMotion motion && _dragging)
		{
			_camera.Position -= motion.Relative / _camera.Zoom;
		}
	}
}
