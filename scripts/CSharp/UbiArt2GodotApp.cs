using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UbiArt2Godot;

// UbiArt2Godot, one-folder version:
//   1. press "Choose folder" and pick the folder that holds the skeleton, packs, animations and textures
//   2. everything is found, baked and shown in the preview
//   3. press "Save as Godot scene"
// Settings live under "Advanced" and normally do not need to be touched.
public partial class UbiArt2GodotApp : Control
{
	// ---- state
	ActorSource.FolderScan? _scan;
	ActorSource? _source;
	BakedActor? _baked;
	CancellationTokenSource? _cancel;
	bool _busy;

	// ---- left column
	Label _folderLabel = null!, _summary = null!, _status = null!;
	HBoxContainer _skeletonRow = null!, _textureRow = null!;
	OptionButton _skeletonPicker = null!;
	Label _textureLabel = null!;
	Button _chooseButton = null!, _saveButton = null!, _cancelButton = null!, _applyButton = null!;
	ProgressBar _progress = null!;
	VBoxContainer _advanced = null!;

	// ---- advanced
	LineEdit _outEdit = null!, _nameEdit = null!;
	SpinBox _fps = null!, _scale = null!, _zScale = null!, _step = null!;
	OptionButton _format = null!, _rules = null!;
	CheckBox _linear = null!, _pngs = null!, _skeleton = null!, _animBones = null!, _activeLengths = null!;

	// ---- preview
	SubViewportContainer _viewportBox = null!;
	SubViewport _viewport = null!;
	Node2D _stage = null!;
	Camera2D _camera = null!;
	Node2D? _previewRoot;
	AnimationPlayer? _player;
	OptionButton _previewAnim = null!;
	Button _playButton = null!;
	HSlider _scrub = null!;
	Label _timeLabel = null!;
	SpinBox _speed = null!;
	RichTextLabel _log = null!;
	bool _dragging;
	bool _paused, _scrubWasPaused;   // pausing = speed 0, so the player keeps its state and resuming can never fail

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
		Log("Press \"Choose folder\" and pick the folder with the skeleton, packs, animations and textures.");
	}

	public override void _Process(double delta)
	{
		if (_player == null || !GodotObject.IsInstanceValid(_player)) return;
		if (string.IsNullOrEmpty(_player.CurrentAnimation.ToString())) return;

		Animation? anim = _player.GetAnimation(_player.CurrentAnimation);
		if (anim == null) return;

		_scrub.MaxValue = anim.Length;
		_scrub.SetValueNoSignal(_player.CurrentAnimationPosition);
		_timeLabel.Text = _player.CurrentAnimationPosition.ToString("0.00") + " / " + anim.Length.ToString("0.00") + " s";
		_playButton.Text = _paused ? "Play" : "Pause";
	}

	// =====================================================================================
	// UI
	// =====================================================================================

	Control BuildLeft()
	{
		var scroll = new ScrollContainer
		{
			CustomMinimumSize = new Vector2(360, 0),
			HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
		};

		var column = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		column.AddThemeConstantOverride("separation", 10);
		scroll.AddChild(column);

		column.AddChild(Btn("Scene converter >", () => GetTree().ChangeSceneToFile("res://scenes/UbiArt2GodotScenes.tscn")));
		column.AddChild(Btn("Frieze converter >", () => GetTree().ChangeSceneToFile("res://scenes/UbiArt2GodotFriezes.tscn")));

		_chooseButton = Btn("Choose folder...", ChooseFolder);
		_chooseButton.CustomMinimumSize = new Vector2(0, 44);
		column.AddChild(_chooseButton);

		_folderLabel = new Label { Text = "No folder chosen", AutowrapMode = TextServer.AutowrapMode.WordSmart };
		_summary = new Label { Text = "", AutowrapMode = TextServer.AutowrapMode.WordSmart };
		column.AddChild(_folderLabel);
		column.AddChild(_summary);

		// only shown when the folder holds more than one skeleton
		_skeletonRow = new HBoxContainer { Visible = false };
		_skeletonRow.AddChild(new Label { Text = "Skeleton" });
		_skeletonPicker = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		_skeletonPicker.ItemSelected += index => { _ = BuildSourceAndBake(); };
		_skeletonRow.AddChild(_skeletonPicker);
		column.AddChild(_skeletonRow);

		// only shown when a pack has no texture
		_textureRow = new HBoxContainer { Visible = false };
		_textureLabel = new Label { SizeFlagsHorizontal = SizeFlags.ExpandFill, AutowrapMode = TextServer.AutowrapMode.WordSmart };
		_textureRow.AddChild(_textureLabel);
		_textureRow.AddChild(Btn("Choose texture...", ChooseMissingTexture));
		column.AddChild(_textureRow);

		_saveButton = Btn("Save as Godot scene", () => _ = SaveAsync());
		_saveButton.CustomMinimumSize = new Vector2(0, 44);
		_saveButton.Disabled = true;
		column.AddChild(_saveButton);

		_cancelButton = Btn("Cancel", () => _cancel?.Cancel());
		_cancelButton.Visible = false;
		column.AddChild(_cancelButton);

		_progress = new ProgressBar { MaxValue = 1, ShowPercentage = false, CustomMinimumSize = new Vector2(0, 12) };
		_status = new Label { Text = "", AutowrapMode = TextServer.AutowrapMode.WordSmart };
		column.AddChild(_progress);
		column.AddChild(_status);

		// ---- advanced (hidden)
		var toggle = new CheckButton { Text = "Advanced" };
		column.AddChild(toggle);

		_advanced = new VBoxContainer { Visible = false };
		_advanced.AddThemeConstantOverride("separation", 6);
		toggle.Toggled += on => _advanced.Visible = on;
		column.AddChild(_advanced);

		_outEdit = new LineEdit { SizeFlagsHorizontal = SizeFlags.ExpandFill };
		_advanced.AddChild(Labeled("Save to", Row(_outEdit, Btn("...", () => PickFolder(p => _outEdit.Text = p)))));
		_nameEdit = new LineEdit { PlaceholderText = "default: folder name" };
		_advanced.AddChild(Labeled("Scene name", _nameEdit));

		_fps = Spin(1, 240, 1, 60);
		_scale = Spin(1, 1024, 1, 64);
		_zScale = Spin(1, 1000, 1, 100);
		_step = Spin(1, 16, 1, 1);
		_advanced.AddChild(Labeled("Frames per second", _fps));
		_advanced.AddChild(Labeled("Pixels per unit", _scale));
		_advanced.AddChild(Labeled("Z -> z_index", _zScale));
		_advanced.AddChild(Labeled("Sample every Nth frame", _step));

		_rules = new OptionButton();
		_rules.AddItem("Auto-detect"); _rules.AddItem("Rayman Legends"); _rules.AddItem("Origins / Jungle Run");
		_advanced.AddChild(Labeled("Bone rules", _rules));

		_format = new OptionButton();
		_format.AddItem("Binary scene (.scn)"); _format.AddItem("Text scene (.tscn)");
		_advanced.AddChild(Labeled("Format", _format));

		_linear = new CheckBox { Text = "Interpolate between frames", ButtonPressed = true };
		_pngs = new CheckBox { Text = "Also export atlas PNGs", ButtonPressed = true };
		_skeleton = new CheckBox { Text = "Add skeleton (Skeleton2D + Bone2D)", ButtonPressed = true };
		_animBones = new CheckBox { Text = "Animate the bones", ButtonPressed = true };
		_activeLengths = new CheckBox { Text = "Origins: use active bone lengths", ButtonPressed = true,
			TooltipText = "Fixes stretched limbs when a pack has other bone lengths than the skeleton. Untick if parts fly apart." };
		_advanced.AddChild(_activeLengths);
		_advanced.AddChild(_linear);
		_advanced.AddChild(_pngs);
		_advanced.AddChild(_skeleton);
		_advanced.AddChild(_animBones);

		_applyButton = Btn("Re-bake with these settings", () => _ = BakeAll());
		_advanced.AddChild(_applyButton);

		return scroll;
	}

	Control BuildRight()
	{
		var vsplit = new VSplitContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };

		var preview = new VBoxContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
		vsplit.AddChild(preview);

		var bar = new HBoxContainer();
		_previewAnim = new OptionButton { CustomMinimumSize = new Vector2(200, 0) };
		_previewAnim.ItemSelected += i => { PlayPreview(_previewAnim.GetItemText((int)i)); FitCamera(); };
		_playButton = Btn("Pause", TogglePlay);
		_speed = Spin(0.05, 4, 0.05, 1);
		_speed.ValueChanged += v => ApplySpeed();
		_timeLabel = new Label();
		bar.AddChild(_previewAnim);
		bar.AddChild(_playButton);
		bar.AddChild(new Label { Text = "speed" });
		bar.AddChild(_speed);
		bar.AddChild(Btn("Fit", FitCamera));
		bar.AddChild(_timeLabel);
		preview.AddChild(bar);

		_scrub = new HSlider { MinValue = 0, MaxValue = 1, Step = 0.001, SizeFlagsHorizontal = SizeFlags.ExpandFill };
		_scrub.DragStarted += () =>
		{
			if (_player == null) return;
			_scrubWasPaused = _paused;
			_paused = true;
			ApplySpeed();
		};
		_scrub.ValueChanged += v =>
		{
			if (_player == null || string.IsNullOrEmpty(_player.CurrentAnimation.ToString())) return;
			_player.Seek(v, true);
		};
		_scrub.DragEnded += _ =>
		{
			// resume where the user let go, if it was playing before the drag
			_paused = _scrubWasPaused;
			ApplySpeed();
		};
		preview.AddChild(_scrub);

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

		_viewport.AddChild(new ColorRect { Color = new Color(0.16f, 0.16f, 0.18f), Position = new Vector2(-20000, -20000), Size = new Vector2(40000, 40000), ZIndex = -4096 });
		_stage = new Node2D();
		_viewport.AddChild(_stage);
		_stage.AddChild(new Line2D { Points = new[] { new Vector2(-24, 0), new Vector2(24, 0) }, Width = 1, DefaultColor = new Color(1, 1, 1, 0.35f), ZIndex = 4000 });
		_stage.AddChild(new Line2D { Points = new[] { new Vector2(0, -24), new Vector2(0, 24) }, Width = 1, DefaultColor = new Color(1, 1, 1, 0.35f), ZIndex = 4000 });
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

	// =====================================================================================
	// 1 · choose folder -> scan -> bake everything
	// =====================================================================================

	void ChooseFolder() => PickFolder(path => _ = LoadFolderAsync(path));

	async Task LoadFolderAsync(string folder)
	{
		if (_busy) return;

		_folderLabel.Text = folder;
		_summary.Text = "Looking at the files...";
		_saveButton.Disabled = true;
		_skeletonRow.Visible = false;
		_textureRow.Visible = false;

		try
		{
			_scan = await Task.Run(() => ActorSource.Scan(folder));   // plain file listing, no Godot objects
		}
		catch (Exception e) { _summary.Text = "Could not read the folder: " + e.Message; return; }

		_summary.Text = _scan.Skeletons.Count + " skeleton(s), " + _scan.Packs.Count + " pack(s), " +
			_scan.Animations.Count + " animation(s), " + _scan.Textures.Count + " texture(s)";

		var missing = new List<string>();
		if (_scan.Skeletons.Count == 0) missing.Add("a skeleton (.skl)");
		if (_scan.Packs.Count == 0) missing.Add("a pack (.pbk)");
		if (_scan.Animations.Count == 0) missing.Add("animations (.anm)");

		if (missing.Count > 0)
		{
			_summary.Text += "\nThis folder is missing " + string.Join(", ", missing) + ". Choose the folder that holds all of them (sub-folders are included).";
			return;
		}

		_skeletonPicker.Clear();
		foreach (string skl in _scan.Skeletons)
			_skeletonPicker.AddItem(Path.GetFileName(skl));
		_skeletonRow.Visible = _scan.Skeletons.Count > 1;
		if (_scan.Skeletons.Count > 1)
			Log("Several skeletons found: pick the one that belongs to the animations you want.");

		_nameEdit.Text = "";
		await BuildSourceAndBake();
	}

	async Task BuildSourceAndBake()
	{
		if (_scan == null || _scan.Skeletons.Count == 0) return;

		string skeleton = _scan.Skeletons[Math.Max(0, _skeletonPicker.Selected)];
		_source = ActorSource.FromScan(_scan, skeleton);

		var noTexture = _source.Banks.Where(b => b.TextureFile == null).Select(b => b.Label).ToList();
		_textureRow.Visible = noTexture.Count > 0;

		if (noTexture.Count > 0)
		{
			_textureLabel.Text = "No texture found for: " + string.Join(", ", noTexture);
			Log("No texture found for " + string.Join(", ", noTexture) + ".");
		}

		await BakeAll();
	}

	void ChooseMissingTexture()
	{
		if (_source == null) return;

		ShowDialog("Texture for the packs without one", DisplayServer.FileDialogMode.OpenFile,
			new[] { "*.png,*.tga,*.dds,*.ckd;Textures", "*.*;All files" },
			file =>
			{
				foreach (BankSource b in _source.Banks.Where(x => x.TextureFile == null)) b.TextureFile = file;
				_textureRow.Visible = false;
				_ = BakeAll();
			});
	}

	// =====================================================================================
	// 2 · bake, preview, save
	// =====================================================================================

	BakeOptions ReadBakeOptions() => new()
	{
		Fps = (float)_fps.Value,
		Scale = (float)_scale.Value,
		Step = (int)_step.Value,
		Rules = (RulesMode)_rules.Selected,
		ActiveBoneLengths = _activeLengths.ButtonPressed
	};

	BuildOptions ReadBuildOptions() => new()
	{
		ZScale = (float)_zScale.Value,
		LinearInterpolation = _linear.ButtonPressed,
		ExportSkeleton = _skeleton.ButtonPressed,
		AnimateSkeleton = _animBones.ButtonPressed
	};

	void SetBusy(bool busy)
	{
		_busy = busy;
		_chooseButton.Disabled = busy;
		_applyButton.Disabled = busy;
		_saveButton.Disabled = busy || _baked == null;
		_cancelButton.Visible = busy;
	}

	async Task BakeAll()
	{
		if (_busy || _source == null) return;

		_cancel = new CancellationTokenSource();
		_baked = null;
		SetBusy(true);

		try
		{
			_baked = await ActorBaker.BakeAsync(_source, _source.Animations, ReadBakeOptions(),
				async (fraction, text) =>
				{
					_progress.Value = fraction;
					_status.Text = text;
					await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
				}, _cancel.Token);

			int failed = 0;
			foreach (BakedAnim a in _baked.Anims)
			{
				if (!a.Ok) { failed++; Log(a.Name + ": FAILED - " + a.Error); }
				foreach (string w in a.Warnings.Take(3)) Log(a.Name + ": " + w);
			}

			Log("Rules used: " + (_baked.LegendsRules ? "Rayman Legends" : "Origins / Jungle Run") + ". " +
				(_baked.Anims.Count - failed) + " of " + _baked.Anims.Count + " animations baked, " + _baked.Patches.Count + " patches.");

			if (_baked.Anims.Any(a => a.Ok)) ShowPreview();
			else _status.Text = "No animation could be baked. See the log.";
		}
		catch (OperationCanceledException) { _status.Text = "Cancelled."; _baked = null; }
		catch (Exception e) { _status.Text = "Failed: " + e.Message; Log("Bake failed: " + e); _baked = null; }
		finally { SetBusy(false); }

		if (_baked != null) _status.Text = "Ready. Check the preview, then save.";
	}

	async Task SaveAsync()
	{
		if (_busy || _baked == null) return;

		string folder = _outEdit.Text.Trim();
		if (folder.Length == 0) { _status.Text = "Open Advanced and choose where to save."; return; }

		try
		{
			string name = _nameEdit.Text.Trim();
			if (name.Length > 0) _baked.Name = name;

			string path = SceneBuilder.Save(_baked, ReadBuildOptions(), folder, _format.Selected == 1, _pngs.ButtonPressed);
			_status.Text = "Saved: " + path;
			Log("Saved " + path);

			string project = ProjectSettings.GlobalizePath("res://").Replace('\\', '/');
			if (!path.Replace('\\', '/').StartsWith(project, StringComparison.OrdinalIgnoreCase))
				Log("That folder is outside the Godot project: copy it into the project to use the scene.");
		}
		catch (Exception e) { _status.Text = "Save failed: " + e.Message; Log("Save failed: " + e); }

		await Task.CompletedTask;
	}

	// =====================================================================================
	// Preview
	// =====================================================================================

	void ShowPreview()
	{
		if (_baked == null) return;

		if (_previewRoot != null) { _previewRoot.QueueFree(); _previewRoot = null; _player = null; }

		_previewRoot = SceneBuilder.Build(_baked, ReadBuildOptions());
		_stage.AddChild(_previewRoot);
		_player = _previewRoot.GetNode<AnimationPlayer>("AnimationPlayer");
		_paused = false;
		ApplySpeed();

		_previewAnim.Clear();
		foreach (string name in _player.GetAnimationList()) _previewAnim.AddItem(name);

		string start = _baked.DefaultAnimation.Length > 0 && _player.HasAnimation(_baked.DefaultAnimation)
			? _baked.DefaultAnimation
			: _player.GetAnimationList().FirstOrDefault() ?? "";

		for (int i = 0; i < _previewAnim.ItemCount; i++)
			if (_previewAnim.GetItemText(i) == start) _previewAnim.Select(i);

		if (start.Length > 0) PlayPreview(start);
		FitCamera();
	}

	void PlayPreview(string name)
	{
		if (_player == null || !_player.HasAnimation(name)) return;
		_player.Play(name);
		ApplySpeed();
	}

	void ApplySpeed()
	{
		if (_player != null && IsInstanceValid(_player)) _player.SpeedScale = _paused ? 0f : (float)_speed.Value;
	}

	void TogglePlay()
	{
		if (_player == null) return;

		_paused = !_paused;

		// if the player has stopped for any reason, start the animation again
		if (!_paused && !_player.IsPlaying())
		{
			string current = _player.CurrentAnimation.ToString();
			string name = current.Length > 0 ? current : _previewAnim.GetItemText(Math.Max(0, _previewAnim.Selected));
			if (_player.HasAnimation(name)) _player.Play(name);
		}

		ApplySpeed();
	}

	void FitCamera()
	{
		if (_baked == null || _baked.Patches.Count == 0) { _camera.Position = Vector2.Zero; _camera.Zoom = Vector2.One; return; }

		Rect2? bounds = null;
		// fit the animation being shown (every frame of it), not the first one that baked
		string shown = _player != null && IsInstanceValid(_player) ? _player.CurrentAnimation.ToString() : "";
		BakedAnim? anim = _baked.Anims.FirstOrDefault(a => a.Ok && a.Name == shown) ?? _baked.Anims.FirstOrDefault(a => a.Ok);
		if (anim != null)
			foreach (PatchSample?[] series in anim.Series.Values)
				foreach (PatchSample? sample in series)
				{
					if (sample == null) continue;
					foreach (Vector2 p in sample.Pos)
						bounds = bounds == null ? new Rect2(p, Vector2.Zero) : bounds.Value.Expand(p);
				}

		if (bounds == null) return;

		Rect2 r = bounds.Value;
		Vector2 view = _viewportBox.Size;
		float zoom = Mathf.Clamp(Mathf.Min(view.X / Mathf.Max(r.Size.X, 1f), view.Y / Mathf.Max(r.Size.Y, 1f)) * 0.85f, 0.02f, 16f);
		_camera.Position = r.GetCenter();
		_camera.Zoom = new Vector2(zoom, zoom);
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
