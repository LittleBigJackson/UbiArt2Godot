using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UbiArt2Godot;
using UbiArtExplorer.Scenes;

// UbiArt2Godot, scene + frieze converter:
//   1. "Choose scene..." picks an .isc.ckd. The game data folder is guessed from where the scene lives.
//   2. The scene is read, its friezes get their textures and are shown in the preview.
//   3. "Save as Godot scene" writes the whole scene, "Save selected friezes" writes each chosen frieze as its own scene.
// A standalone frieze file (.frz.ckd) can be opened too; it goes through the same frieze builder.
public partial class SceneConverterApp : Control
{
	// ---- state
	readonly AssetIndex _index = new();
	string _root = "";
	bool _indexed;
	bool _rootManual;   // the user picked the game data folder: never replace it with a guess
	SceneModel? _model;
	CancellationTokenSource? _cancel;
	bool _busy;
	bool _friezeFile;   // the loaded model came from a standalone frieze file

	// ---- left column
	Label _sceneLabel = null!, _rootLabel = null!, _summary = null!, _status = null!;
	Button _chooseButton = null!, _frzButton = null!, _saveButton = null!, _saveFriezesButton = null!, _cancelButton = null!, _applyButton = null!;
	ProgressBar _progress = null!;
	ItemList _friezeList = null!;
	LineEdit _filter = null!;
	VBoxContainer _advanced = null!;

	// ---- advanced
	LineEdit _outEdit = null!, _nameEdit = null!;
	SpinBox _scale = null!, _zScale = null!;
	OptionButton _format = null!;
	CheckBox _levelDesign = null!, _atmosphere = null!, _actors = null!, _portable = null!, _separate = null!;
	OptionButton _layout = null!, _collision = null!, _texFilter = null!;
	CheckBox _vertexColors = null!, _outlines = null!, _pngs = null!, _meshCentre = null!;

	// ---- actor conversion
	CheckBox _convertActors = null!, _defaultAnimOnly = null!;
	ItemList _actorList = null!;

	Dictionary<string, ConvertedActor>? _previewActors;

	// ---- preview
	SubViewportContainer _viewportBox = null!;
	SubViewport _viewport = null!;
	Node2D _stage = null!;
	Camera2D _camera = null!;
	Node2D? _previewRoot;
	Dictionary<int, Polygon2D> _friezeNodes = new();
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
		Log("Press \"Choose scene...\" and pick an .isc.ckd file.");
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
		column.AddChild(Btn("Frieze converter >", () => GetTree().ChangeSceneToFile("res://scenes/UbiArt2GodotFriezes.tscn")));

		_chooseButton = Btn("Choose scene (.isc.ckd)...", ChooseScene);
		_chooseButton.CustomMinimumSize = new Vector2(0, 44);
		column.AddChild(_chooseButton);

		_frzButton = Btn("Or open a frieze file (.frz.ckd)...", ChooseFriezeFile);
		column.AddChild(_frzButton);

		_sceneLabel = new Label { Text = "No scene loaded", AutowrapMode = TextServer.AutowrapMode.WordSmart };
		_rootLabel = new Label { Text = "", AutowrapMode = TextServer.AutowrapMode.WordSmart };
		_summary = new Label { Text = "", AutowrapMode = TextServer.AutowrapMode.WordSmart };
		column.AddChild(_sceneLabel);
		column.AddChild(_rootLabel);
		column.AddChild(Btn("Change game data folder...", ChooseRoot));
		column.AddChild(_summary);

		_saveButton = Btn("Save as Godot scene", () => _ = SaveSceneAsync());
		_saveButton.CustomMinimumSize = new Vector2(0, 44);
		_saveButton.Disabled = true;
		column.AddChild(_saveButton);

		_separate = new CheckBox { Text = "Also save every frieze as its own scene (pieces)" };
		column.AddChild(_separate);

		_convertActors = new CheckBox { Text = "Also convert the actors used in this scene" };
		_defaultAnimOnly = new CheckBox { Text = "Save the default animation only (much faster, far less memory)", ButtonPressed = true, Visible = false };
		_actorList = new ItemList { SelectMode = ItemList.SelectModeEnum.Multi, CustomMinimumSize = new Vector2(0, 160), Visible = false,
			TooltipText = "Select the actors to convert. Nothing selected = all of them." };
		var previewActors = Btn("Update actors in preview", () => _ = PreviewActorsAsync());
		previewActors.Visible = false;
		_convertActors.Toggled += on =>
		{
			_defaultAnimOnly.Visible = _actorList.Visible = previewActors.Visible = on;
			if (on) _ = PreviewActorsAsync();
			else { _previewActors = null; RebuildPreview(); }
		};
		column.AddChild(_convertActors);
		column.AddChild(_defaultAnimOnly);
		column.AddChild(_actorList);
		column.AddChild(previewActors);
		var saveActors = Btn("Save selected actors as scenes", () => _ = SaveActorsAsync());
		saveActors.Visible = false;
		_convertActors.Toggled += on => saveActors.Visible = on;
		column.AddChild(saveActors);

		_cancelButton = Btn("Cancel", () => _cancel?.Cancel());
		_cancelButton.Visible = false;
		column.AddChild(_cancelButton);

		_progress = new ProgressBar { MaxValue = 1, ShowPercentage = false, CustomMinimumSize = new Vector2(0, 12) };
		_status = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
		column.AddChild(_progress);
		column.AddChild(_status);

		// ---- friezes
		column.AddChild(new Label { Text = "Friezes (select some to save them on their own, or to find them in the preview)" });
		_filter = new LineEdit { PlaceholderText = "filter by name", ClearButtonEnabled = true };
		_filter.TextChanged += _ => FillFriezeList();
		column.AddChild(_filter);
		_friezeList = new ItemList { SelectMode = ItemList.SelectModeEnum.Multi, CustomMinimumSize = new Vector2(0, 200) };
		_friezeList.MultiSelected += (index, selected) => { if (selected) OnFriezeSelected((int)index); };
		column.AddChild(_friezeList);
		column.AddChild(Row(
			Btn("All", () => { for (int i = 0; i < _friezeList.ItemCount; i++) _friezeList.Select(i, false); }),
			Btn("None", () => _friezeList.DeselectAll())));
		column.AddChild(Row(
			Btn("Show only selected", ShowOnlySelected),
			Btn("Hide selected", HideSelected),
			Btn("Show all", () => RebuildPreview())));
		_saveFriezesButton = Btn("Save selected friezes as scenes", () => SaveSelectedFriezes());
		_saveFriezesButton.Disabled = true;
		column.AddChild(_saveFriezesButton);

		// ---- advanced
		var toggle = new CheckButton { Text = "Advanced" };
		column.AddChild(toggle);

		_advanced = new VBoxContainer { Visible = false };
		_advanced.AddThemeConstantOverride("separation", 6);
		toggle.Toggled += on => _advanced.Visible = on;
		column.AddChild(_advanced);

		_outEdit = new LineEdit { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		_advanced.AddChild(Labeled("Save to", Row(_outEdit, Btn("...", () => PickFolder(p => _outEdit.Text = p)))));
		_nameEdit = new LineEdit { PlaceholderText = "default: scene file name" };
		_advanced.AddChild(Labeled("Scene name", _nameEdit));

		_scale = Spin(1, 1024, 1, 64);
		_zScale = Spin(1, 1000, 1, 100);
		_advanced.AddChild(Labeled("Pixels per unit", _scale));
		_advanced.AddChild(Labeled("Z -> z_index", _zScale));

		_format = new OptionButton();
		_format.AddItem("Binary scene (.scn)"); _format.AddItem("Text scene (.tscn)");
		_advanced.AddChild(Labeled("Format", _format));

		_layout = new OptionButton();
		_layout.AddItem("Auto-detect"); _layout.AddItem("Rayman Legends"); _layout.AddItem("Origins / Jungle Run");
		_layout.TooltipText = "File layout of the scene. Changing it reloads the scene.";
		_layout.ItemSelected += index => { if (_model != null && !_busy) _ = LoadAsync(_model.SourceFile, _friezeFile); };
		_advanced.AddChild(Labeled("Scene layout", _layout));

		_collision = new OptionButton();
		_collision.AddItem("No collision"); _collision.AddItem("Level-design friezes"); _collision.AddItem("All friezes");
		_collision.Select(1);
		_advanced.AddChild(Labeled("Collision (StaticBody2D)", _collision));

		_texFilter = new OptionButton();
		_texFilter.AddItem("Linear"); _texFilter.AddItem("Nearest (pixel exact)");
		_advanced.AddChild(Labeled("Texture filter", _texFilter));

		_levelDesign = new CheckBox { Text = "Show level-design friezes (collision, invisible)" };
		_atmosphere = new CheckBox { Text = "Show fog / light friezes (faded)", ButtonPressed = false };
		_actors = new CheckBox { Text = "Add actors as placeholder markers", ButtonPressed = true };
		_portable = new CheckBox { Text = "Portable textures (decompress, bigger files)" };
		_advanced.AddChild(_levelDesign);
		_advanced.AddChild(_atmosphere);
		_advanced.AddChild(_actors);
		_advanced.AddChild(_portable);

		_outlines = new CheckBox { Text = "Add terrain outlines (closed Path2D per frieze)", ButtonPressed = false,
			TooltipText = "The cooked scene keeps the finished mesh, not the spline. The outline is recovered from the mesh boundary." };
		_meshCentre = new CheckBox { Text = "Sort friezes by mesh centre", ButtonPressed = false,
			TooltipText = "Deep meshes (layered foliage, chains) are ordered by the middle of their depth range instead of the frieze origin." };
		_vertexColors = new CheckBox { Text = "Use baked vertex colours", ButtonPressed = true };
		_pngs = new CheckBox { Text = "Also export textures as PNG" };
		_advanced.AddChild(_outlines);
		_advanced.AddChild(_meshCentre);
		_advanced.AddChild(_vertexColors);
		_advanced.AddChild(_pngs);

		_applyButton = Btn("Rebuild preview with these settings", () => RebuildPreview());
		_advanced.AddChild(_applyButton);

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

		_viewport = new SubViewport { TransparentBg = false, HandleInputLocally = false };
		_viewportBox.AddChild(_viewport);

		_viewport.AddChild(new ColorRect { Color = new Color(0.16f, 0.16f, 0.18f), Position = new Vector2(-200000, -200000), Size = new Vector2(400000, 400000), ZIndex = -4096 });
		_stage = new Node2D();
		_viewport.AddChild(_stage);
		_stage.AddChild(new Line2D { Points = new[] { new Vector2(-24, 0), new Vector2(24, 0) }, Width = 1, DefaultColor = new Color(1, 1, 1, 0.5f), ZIndex = 4000 });
		_stage.AddChild(new Line2D { Points = new[] { new Vector2(0, -24), new Vector2(0, 24) }, Width = 1, DefaultColor = new Color(1, 1, 1, 0.5f), ZIndex = 4000 });
		_camera = new Camera2D();
		_viewport.AddChild(_camera);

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

	static SpinBox Spin(double min, double max, double step, double value) =>
		new SpinBox { MinValue = min, MaxValue = max, Step = step, Value = value };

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

	void ChooseScene() =>
		ShowDialog("Choose a scene", DisplayServer.FileDialogMode.OpenFile, new[] { "*.ckd,*.isc;Scenes (.isc.ckd)", "*.*;All files" }, p => _ = LoadAsync(p, false));

	void ChooseFriezeFile() =>
		ShowDialog("Choose a frieze file", DisplayServer.FileDialogMode.OpenFile, new[] { "*.ckd,*.frz;Friezes (.frz.ckd)", "*.*;All files" }, p => _ = LoadAsync(p, true));

	void ChooseRoot() =>
		PickFolder(p => { _root = p; _rootManual = true; _indexed = false; UpdateRootLabel(); if (_model != null) _ = LoadAsync(_model.SourceFile, _friezeFile); });

	// =====================================================================================
	// Loading
	// =====================================================================================

	static bool IsInside(string file, string folder)
	{
		string f = file.Replace('\\', '/'), d = folder.Replace('\\', '/').TrimEnd('/') + "/";
		return f.StartsWith(d, StringComparison.OrdinalIgnoreCase);
	}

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

	void SetBusy(bool busy)
	{
		_busy = busy;
		_chooseButton.Disabled = busy;
		_frzButton.Disabled = busy;
		_applyButton.Disabled = busy;
		_saveButton.Disabled = busy || _model == null;
		_saveFriezesButton.Disabled = busy || _model == null;
		_cancelButton.Visible = busy;
	}

	async Task LoadAsync(string file, bool friezeFile)
	{
		if (_busy) return;

		_cancel = new CancellationTokenSource();
		SetBusy(true);
		_friezeFile = friezeFile;
		_model = null;
		_friezeList.Clear();
		_actorList.Clear();
		_previewActors = null;
		_summary.Text = "";
		_sceneLabel.Text = file;

		try
		{
			_status.Text = "Reading the file...";
			await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);

			RulesMode layout = (RulesMode)_layout.Selected;   // read the UI here, not on the worker thread

			// pure parsing: no Godot objects on the worker thread
			SceneModel model = await Task.Run(() =>
			{
				byte[] bytes = File.ReadAllBytes(file);
				return friezeFile ? SceneModel.ParseFriezeFile(bytes, file) : SceneModel.ParseScene(bytes, file, layout);
			});

			if (model.Data.Friezes.Count == 0 && model.Data.Actors.Count == 0)
			{
				_summary.Text = friezeFile
					? "No frieze found in this file. Frieze files are read with the scene reader's frieze scan, which may not cover this layout."
					: "Nothing found in this file. Is it an .isc.ckd?";
				return;
			}

			// A guessed folder belongs to the scene it was guessed for: a scene from another game (or another dump) must not
			// keep using it, or none of its friezes are found and nothing gets a texture.
			if (_root.Length == 0 || (!_rootManual && !IsInside(file, _root))) { _root = GuessRoot(file); _indexed = false; }
			else if (!IsInside(file, _root)) Log("Note: this scene is not inside the game data folder you chose. Use \"Change game data folder...\" if its friezes are not found.");

			if (!_indexed && Directory.Exists(_root))
			{
				_status.Text = "Indexing " + _root + "...";
				await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
				string root = _root;
				await Task.Run(() => _index.Build(root));   // file listing only
				_indexed = true;
			}

			UpdateRootLabel();

			// Origins / Jungle Run levels are split over several scenes (art, level design, graph...): pull them in
			if (model.Origins && _indexed)
			{
				_status.Text = "Loading sub-scenes...";
				await model.LoadSubScenesAsync(_index, async (fraction, text) =>
				{
					_progress.Value = fraction;
					_status.Text = text;
					await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
				}, _cancel.Token);

				foreach (string note in model.Notes) Log(note);
			}

			await model.ResolveAsync(_indexed ? _index : null,
				async (fraction, text) =>
				{
					_progress.Value = fraction;
					_status.Text = text;
					await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
				}, _cancel.Token);

			_model = model;
			_nameEdit.Text = "";

			int withMesh = model.Pieces.Count(p => p.HasMesh);
			int textured = model.Pieces.Count(p => p.Texture != null);

			_summary.Text = (model.Origins ? "Origins / Jungle Run" : "Rayman Legends") + " layout: " +
				model.Data.Actors.Count + " actors (" + model.Data.Actors.Count(a => a.IsSubScene) + " sub-scenes), " +
				model.Pieces.Count + " friezes (" + withMesh + " with a mesh, " + textured + " with a texture)." +
				(model.Origins ? "\nOrigins friezes get a generated mesh (outline + texture size), not the game's final one." : "");

			if (!model.Data.HierarchyOk && model.Data.Actors.Count > 0)
				Log("Sub-scene nesting could not be rebuilt: positions of nested objects are local.");

			foreach (FriezePiece p in model.Pieces.Where(p => p.Problem.Length > 0).Take(15))
				Log(p.Name + ": " + p.Problem);
			if (model.Pieces.Count(p => p.Problem.Length > 0) > 15)
				Log("... more in the report that is saved next to the scene.");

			FillFriezeList();
			FillActorList();
			RebuildPreview();
			_status.Text = "Ready. Check the preview, then save.";

			// the box was already ticked: show this scene's actors once loading has finished
			if (_convertActors.ButtonPressed) Callable.From(() => _ = PreviewActorsAsync()).CallDeferred();
		}
		catch (OperationCanceledException) { _status.Text = "Cancelled."; _model = null; }
		catch (Exception e) { _status.Text = "Failed: " + e.Message; Log("Load failed: " + e); _model = null; }
		finally { SetBusy(false); }
	}

	void FillActorList()
	{
		_actorList.Clear();
		if (_model == null) return;

		var groups = _model.Data.Actors
			.Where(x => !x.IsSubScene && x.TemplatePath.Length > 0)
			.GroupBy(x => SceneActorConverter.Key(x.TemplatePath))
			.OrderBy(g => g.Key);

		foreach (var g in groups)
		{
			string template = g.First().TemplatePath;
			int item = _actorList.AddItem(Path.GetFileName(template) + "  x" + g.Count());
			_actorList.SetItemMetadata(item, template);
			_actorList.SetItemTooltip(item, template);
		}
	}

	void FillFriezeList()
	{
		_friezeList.Clear();
		if (_model == null) return;

		string filter = _filter.Text.Trim();

		foreach (FriezePiece p in _model.Pieces)
		{
			if (filter.Length > 0 && p.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;

			string tag = !p.HasMesh ? "[no mesh] " : p.Class == FriezeClass.LevelDesign ? "[level design] " : p.Class == FriezeClass.Atmosphere ? "[fog/light] " : "";
			int item = _friezeList.AddItem(tag + p.Name);
			_friezeList.SetItemMetadata(item, p.Index);
		}
	}

	// =====================================================================================
	// Options, preview
	// =====================================================================================

	SceneOptions ReadOptions() => new()
	{
		Scale = (float)_scale.Value,
		ZScale = (float)_zScale.Value,
		ShowLevelDesign = _levelDesign.ButtonPressed,
		ShowAtmosphere = _atmosphere.ButtonPressed,
		IncludeActors = _actors.ButtonPressed,
		PortableTextures = _portable.ButtonPressed,
		NearestFilter = _texFilter.Selected == 1,
		SortByMeshCentre = _meshCentre.ButtonPressed,
		UseVertexColors = _vertexColors.ButtonPressed,
		AddOutlines = _outlines.ButtonPressed,
		Collision = (CollisionMode)_collision.Selected
	};

	void RebuildPreview()
	{
		if (_previewRoot != null) { _previewRoot.QueueFree(); _previewRoot = null; }
		_friezeNodes = new Dictionary<int, Polygon2D>();
		if (_model == null) return;

		try
		{
			SceneOptions options = ReadOptions();
			options.PortableTextures = false;   // the preview shows the textures as they are
			if (_previewActors != null) options.IncludeActors = true;
			_previewRoot = SceneConverter.BuildScene(_model, options, out _friezeNodes, _previewActors);
			_stage.AddChild(_previewRoot);
			FitCamera();
		}
		catch (Exception e) { _status.Text = "Preview failed: " + e.Message; Log("Preview failed: " + e); }
	}

	Rect2? BoundsOf(IEnumerable<Polygon2D> nodes)
	{
		Rect2? bounds = null;

		foreach (Polygon2D node in nodes)
			foreach (Vector2 p in node.Polygon)
			{
				Vector2 world = node.Transform * p;
				bounds = bounds == null ? new Rect2(world, Vector2.Zero) : bounds.Value.Expand(world);
			}

		return bounds;
	}

	void ZoomTo(Rect2 r)
	{
		Vector2 view = _viewportBox.Size;
		float zoom = Mathf.Clamp(Mathf.Min(view.X / Mathf.Max(r.Size.X, 1f), view.Y / Mathf.Max(r.Size.Y, 1f)) * 0.85f, 0.005f, 16f);
		_camera.Position = r.GetCenter();
		_camera.Zoom = new Vector2(zoom, zoom);
	}

	void FitCamera()
	{
		// the ground friezes of a level are far longer than the rest: fit the visible ones
		Rect2? bounds = BoundsOf(_friezeNodes.Values.Where(n => n.Visible));
		if (bounds == null) { _camera.Position = Vector2.Zero; _camera.Zoom = new Vector2(0.25f, 0.25f); return; }
		ZoomTo(bounds.Value);
	}

	HashSet<int> SelectedPieces() => _friezeList.GetSelectedItems().Select(i => (int)_friezeList.GetItemMetadata(i)).ToHashSet();

	// bisect the preview: show only some friezes, or hide the ones that look wrong, then read their names in the list
	void ShowOnlySelected()
	{
		HashSet<int> selected = SelectedPieces();
		if (selected.Count == 0) { _status.Text = "Select some friezes in the list first."; return; }
		foreach (var (index, node) in _friezeNodes) node.Visible = selected.Contains(index);
	}

	void HideSelected()
	{
		HashSet<int> selected = SelectedPieces();
		foreach (var (index, node) in _friezeNodes) if (selected.Contains(index)) node.Visible = false;
	}

	void OnFriezeSelected(int listIndex)
	{
		int pieceIndex = (int)_friezeList.GetItemMetadata(listIndex);

		if (_model != null && pieceIndex >= 0 && pieceIndex < _model.Pieces.Count)
		{
			FriezePiece piece = _model.Pieces[pieceIndex];
			SceneFrieze f = piece.Frieze;
			Log(piece.Name + " [" + piece.Class + "] cfg=" + f.ConfigPath +
				"\n    pos " + f.WorldX.ToString("0.##") + "," + f.WorldY.ToString("0.##") + " z " + f.WorldZ.ToString("0.##") +
				" scale " + f.WorldScaleX.ToString("0.##") + "," + f.WorldScaleY.ToString("0.##") + " angle " + f.WorldAngle.ToString("0.##") +
				"\n    outline " + f.Outline.Count + " pts, loop " + f.Loop + ", mesh " + f.Vertices.Count + " verts, texture " +
				(piece.Texture == null ? "none" : piece.Texture.GetWidth() + "x" + piece.Texture.GetHeight()) +
				", strip " + f.CfgHeight.ToString("0.##") + " x " + f.CfgLength.ToString("0.##") +
				(piece.Additive ? ", additive" : "") + (piece.BacklightOnly ? ", backlight only" : ""));
		}

		if (_friezeNodes.TryGetValue(pieceIndex, out Polygon2D? node) && BoundsOf(new[] { node }) is Rect2 r)
			ZoomTo(r.Grow(32f));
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

	// =====================================================================================
	// Saving
	// =====================================================================================

	List<string> ChosenTemplates()
	{
		int[] selected = _actorList.GetSelectedItems();
		IEnumerable<int> items = selected.Length > 0 ? selected : Enumerable.Range(0, _actorList.ItemCount);
		return items.Select(i => (string)_actorList.GetItemMetadata(i)).ToList();
	}

	// defaultOnly: the preview only needs one animation; saving follows the checkbox
	Task<Dictionary<string, ConvertedActor>> ConvertActorsAsync(List<string> templates, SceneOptions options, string? folder, bool text, bool pngs, bool inLevel = true) =>
		SceneActorConverter.ConvertAsync(templates, _index,
			new BakeOptions { Scale = options.Scale, ActiveBoneLengths = _model!.Origins },
			new BuildOptions { ZScale = options.ZScale, FlatDepth = inLevel },
			folder == null || _defaultAnimOnly.ButtonPressed, folder, text, pngs, Log,
			async (fraction, message) =>
			{
				_progress.Value = fraction;
				_status.Text = message;
				await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
			}, _cancel!.Token);

	async Task PreviewActorsAsync()
	{
		if (_busy || _model == null || _actorList.ItemCount == 0) return;
		if (!_indexed) { _status.Text = "Actors need the game data folder. Choose it first."; return; }

		_cancel = new CancellationTokenSource();
		SetBusy(true);

		try
		{
			List<string> templates = ChosenTemplates();
			_previewActors = await ConvertActorsAsync(templates, ReadOptions(), null, false, false);
			RebuildPreview();
			int placed = _model.Data.Actors.Count(x => !x.IsSubScene && x.TemplatePath.Length > 0 &&
				_previewActors.ContainsKey(SceneActorConverter.Key(x.TemplatePath)));
			_status.Text = "Converted " + _previewActors.Count + " of " + templates.Count + " actor templates, placed " + placed + " actors.";
			Log(_status.Text);
		}
		catch (OperationCanceledException) { _status.Text = "Cancelled."; }
		catch (Exception e) { _status.Text = "Actor preview failed: " + e.Message; Log("Actor preview failed: " + e); }
		finally { SetBusy(false); }
	}

	// standalone actor scenes, without saving the level (same output as the actor converter)
	async Task SaveActorsAsync()
	{
		if (_busy || _model == null) return;

		string folder = _outEdit.Text.Trim();
		if (folder.Length == 0) { _status.Text = "Open Advanced and choose where to save."; return; }
		if (!_indexed) { _status.Text = "Actors need the game data folder. Choose it first."; return; }

		int[] selected = _actorList.GetSelectedItems();
		if (selected.Length == 0) { _status.Text = "Select one or more actors in the list first."; return; }

		string name = _nameEdit.Text.Trim().Length > 0 ? _nameEdit.Text.Trim() : _model.Name;
		string dir = Path.Combine(folder, ActorSource.Sanitize(name), "actors_standalone");

		_cancel = new CancellationTokenSource();
		SetBusy(true);

		try
		{
			List<string> templates = ChosenTemplates();
			var saved = await ConvertActorsAsync(templates, ReadOptions(), dir, _format.Selected == 1, _pngs.ButtonPressed, inLevel: false);
			_status.Text = "Saved " + saved.Count + " of " + templates.Count + " actor(s) to " + dir;
			Log(_status.Text);
		}
		catch (OperationCanceledException) { _status.Text = "Cancelled."; }
		catch (Exception e) { _status.Text = "Saving actors failed: " + e.Message; Log("Saving actors failed: " + e); }
		finally { SetBusy(false); }
	}

	// saving goes through the temp folder first, so both drives need room
	void WarnIfLowSpace(string folder)
	{
		foreach (string path in new[] { Path.GetTempPath(), ProjectSettings.GlobalizePath(folder) })
		{
			try
			{
				var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);
				double free = drive.AvailableFreeSpace / (1024.0 * 1024 * 1024);
				if (free < 2.0) Log("Low disk space on " + drive.Name + ": " + free.ToString("0.00") + " GB free. Saving may fail.");
			}
			catch (Exception) { /* the free space is only a hint */ }
		}
	}

	async Task SaveSceneAsync()
	{
		if (_busy || _model == null) return;

		string folder = _outEdit.Text.Trim();
		if (folder.Length == 0) { _status.Text = "Open Advanced and choose where to save."; return; }

		SceneModel model = _model;
		_cancel = new CancellationTokenSource();
		SetBusy(true);

		try
		{
			string name = _nameEdit.Text.Trim();
			if (name.Length > 0) model.Name = name;

			WarnIfLowSpace(folder);

			// read the UI before the first await
			SceneOptions options = ReadOptions();
			bool text = _format.Selected == 1, separate = _separate.ButtonPressed, pngs = _pngs.ButtonPressed;
			Dictionary<string, ConvertedActor>? actors = null;

			if (_convertActors.ButtonPressed && _actorList.ItemCount > 0)
			{
				if (!_indexed) { _status.Text = "Actors need the game data folder. Choose it first."; return; }

				List<string> templates = ChosenTemplates();

				options.IncludeActors = true;
				string actorDir = Path.Combine(folder, ActorSource.Sanitize(model.Name), "actors");

				actors = await ConvertActorsAsync(templates, options, actorDir, text, pngs);

				Log("Converted " + actors.Count + " of " + templates.Count + " actor templates. See actors/actors_report.txt for the rest.");
				if (actors.Values.Any(x => x.Scene == null))
					Log("Actor scenes outside the Godot project cannot be instanced: the level keeps markers for them.");
			}

			_status.Text = "Saving...";
			string path = SceneConverter.SaveScene(model, options, folder, text, separate, pngs, actors);
			_status.Text = "Saved: " + path;
			Log("Saved " + path);
			WarnIfOutsideProject(path);
		}
		catch (OperationCanceledException) { _status.Text = "Cancelled. The level scene was not saved."; }
		catch (Exception e) { _status.Text = "Save failed: " + e.Message; Log("Save failed: " + e); }
		finally { SetBusy(false); }
	}

	void SaveSelectedFriezes()
	{
		if (_busy || _model == null) return;

		int[] selected = _friezeList.GetSelectedItems();
		if (selected.Length == 0) { _status.Text = "Select one or more friezes in the list first."; return; }

		string folder = _outEdit.Text.Trim();
		if (folder.Length == 0) { _status.Text = "Open Advanced and choose where to save."; return; }

		try
		{
			string name = ActorSource.Sanitize(_nameEdit.Text.Trim().Length > 0 ? _nameEdit.Text.Trim() : _model.Name);
			string dir = Path.Combine(folder, name, "friezes");

			List<int> indices = selected.Select(i => (int)_friezeList.GetItemMetadata(i)).ToList();
			List<string> written = SceneConverter.SaveFriezes(_model, indices, ReadOptions(), dir, _format.Selected == 1);

			int skipped = indices.Count - written.Count;
			_status.Text = "Saved " + written.Count + " frieze(s) to " + dir + (skipped > 0 ? " (" + skipped + " had no mesh)" : "");
			Log(_status.Text);
			if (written.Count > 0) WarnIfOutsideProject(written[0]);
		}
		catch (Exception e) { _status.Text = "Save failed: " + e.Message; Log("Save failed: " + e); }
	}

	void WarnIfOutsideProject(string path)
	{
		string project = ProjectSettings.GlobalizePath("res://").Replace('\\', '/');
		if (!path.Replace('\\', '/').StartsWith(project, StringComparison.OrdinalIgnoreCase))
			Log("That folder is outside the Godot project: copy it into the project to use the scene.");
	}
}
