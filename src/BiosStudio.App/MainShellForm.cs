using System.Drawing.Drawing2D;
using System.Text;
using BiosStudio.App.Dialogs;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.App.Views;
using BiosStudio.Core.Abstractions;

namespace BiosStudio.App;

/// <summary>
/// Unified Multi-Workspace Studio Shell for BIOSAnything — Universal BIOS Editor.
/// Works identically on every UEFI (AMI Aptio, InsydeH2O, Phoenix SCT, EDK2) and Legacy BIOS
/// (AMIBIOS6/8, Award 4.51PG / Phoenix-Award 6.00PG, Phoenix 4.0 / FirstBIOS) and wrapped vendor update files.
/// Layout (v2): top app bar · action toolbar · left navigation rail · content host · status bar.
/// </summary>
public sealed class MainShellForm : Form
{
    private static readonly string[] NavNames = ["Dashboard", "Setup & Menus", "Firmware Tree", "Patch Studio", "Hardware Tables", "Customize"];
    private static readonly string[] NavGlyphs = ["dashboard", "sliders", "tree", "bolt", "table", "image"];

    private StudioSession? _session;
    private int _activeTab = -1;
    private bool _loading;
    private bool _skipClosePrompt;
    private bool _replacing;

    // State mirrored across theme rebuilds
    private string _statusText = "Ready — Open any UEFI or Legacy BIOS image (Ctrl+O) or drag-and-drop a file onto this window.";
    private string _familyText = "";
    private string _sizeText = "";
    private string _recipeText = "";
    private Color _recipeColor;

    // ---- Shell chrome (rebuilt on theme change) ----
    private Panel? _topBar;
    private Panel? _actionBar;
    private Panel? _body;
    private Panel? _statusBar;
    private Panel? _navRail;
    private Panel? _navHost;
    private Panel? _contentHost;
    private Panel? _pillHost;
    private FlowLayoutPanel? _toolbarFlow;
    private FlowLayoutPanel? _statusRight;
    private UiEmptyState? _emptyState;
    private UiNavButton[] _navButtons = [];
    private AppMark? _appMark;
    private FilePill? _filePill;
    private Label? _lblAppName;
    private Label? _lblPlatform;
    private Label? _lblVersion;
    private Label? _lblRailHint;
    private UiButton? _btnTheme;
    private UiButton? _btnOpen;
    private UiButton? _btnUnwrap;
    private UiButton? _btnSave;
    private UiButton? _btnExportSetupVar;
    private UiButton? _btnChangelog;
    private UiButton? _btnUndo;
    private UiButton? _btnSearch;
    private UiChip? _auditPill;
    private Label? _lblStatus;
    private Label? _lblRecipes;
    private Label? _lblFamily;
    private Label? _lblSize;
    private Label? _dot1;
    private Label? _dot2;
    private ProgressBar? _pbBusy;

    // ---- Views (recreated on theme change, bound to the same StudioSession) ----
    private DashboardView? _dashboardView;
    private SetupEditorView? _setupView;
    private FirmwareTreeView? _treeView;
    private RecipesView? _recipesView;
    private HardwareTablesView? _hardwareView;
    private CustomizeView? _customizeView;
    private Control[] _views = [];

    public MainShellForm(string? initialRomPath = null)
        : this(initialRomPath, null, 0, "", "", "", "", default)
    {
    }

    /// <summary>
    /// Replacement shell for a theme switch: same <see cref="StudioSession"/> instance, same page, status text,
    /// recipe counts and window bounds — no ROM reload from disk. Created by <see cref="ToggleTheme"/>.
    /// </summary>
    internal MainShellForm(StudioSession session, int activeTab, string statusText, string familyText,
        string sizeText, string recipeText, Color recipeColor, Rectangle bounds, FormWindowState windowState)
        : this(null, session, activeTab, statusText, familyText, sizeText, recipeText, recipeColor)
    {
        StartPosition = FormStartPosition.Manual;
        if (bounds.Width > 200 && bounds.Height > 200) Bounds = bounds;
        if (windowState == FormWindowState.Maximized) WindowState = FormWindowState.Maximized;
    }

    private MainShellForm(string? initialRomPath, StudioSession? reuseSession, int activeTab, string statusText,
        string familyText, string sizeText, string recipeText, Color recipeColor)
    {
        Text = "BIOSAnything — Universal BIOS Editor";
        float dpi = 1f;
        try
        {
            using var g = CreateGraphics();
            if (g.DpiX > 0) dpi = g.DpiX / 96f;
        }
        catch { /* keep 1.0 */ }
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1920, 1080);
        Size = new Size(Math.Min((int)Math.Round(1440 * dpi), wa.Width), Math.Min((int)Math.Round(920 * dpi), wa.Height));
        MinimumSize = new Size((int)Math.Round(1120 * dpi), (int)Math.Round(720 * dpi));
        StartPosition = FormStartPosition.CenterScreen;
        KeyPreview = true;
        AllowDrop = true;
        Ui.DarkForm(this);
        _recipeColor = Ui.Muted;

        if (reuseSession != null)
        {
            _session = reuseSession;
            _activeTab = activeTab;
            _statusText = statusText ?? "";
            _familyText = familyText ?? "";
            _sizeText = sizeText ?? "";
            _recipeText = recipeText ?? "";
            _recipeColor = recipeColor;
        }

        BuildChrome();
        WireFormEvents();

        if (_session == null)
        {
            ShowEmptyState();
            Shown += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(initialRomPath) && File.Exists(initialRomPath))
                    OpenRomAsync(initialRomPath);
            };
        }
        else
        {
            _session.ChangesUpdated += OnSessionChangesUpdated;
            BindViews(_session);
            UpdateFileInfo();
            UpdateToolbarAndBadges();
            ApplyStatusRight();
            _activeTab = Math.Clamp(_activeTab, 0, _views.Length - 1);
            SwitchTab(_activeTab);
            UpdateNavState();
        }
    }

    private int Px(double v) => UiScale.Px(this, v);

    /// <summary>Loads a ROM file into the shell (programmatic entry, same path as <c>OpenRomAsync</c>).</summary>
    public void LoadRomFile(string path)
    {
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path)) OpenRomAsync(path, skipDirtyPrompt: true);
    }

    // ================= UI Construction =================

    private void BuildChrome()
    {
        SuspendLayout();
        try
        {
            BuildTopBar();
            BuildActionBar();
            BuildBody();
            BuildStatusBar();
            BuildEmptyStateAndViews();

            Controls.Add(_body);
            Controls.Add(_statusBar);
            Controls.Add(_actionBar);
            Controls.Add(_topBar);
            _body!.BringToFront();
        }
        finally
        {
            ResumeLayout(true);
        }

        UpdateNavState();
        ApplyStatusRight();
        UpdateFileInfo();
        UpdateToolbarAndBadges();
        UpdateThemeButton();
        LayoutTopBar();
        PositionAuditPill();
        if (_session == null) ShowEmptyState();
    }

    private void BuildTopBar()
    {
        _topBar = new Panel { Dock = DockStyle.Top, Height = Px(56), BackColor = Ui.Bar };
        _topBar.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Border);
            e.Graphics.DrawLine(pen, 0, _topBar.Height - 1, _topBar.Width, _topBar.Height - 1);
        };

        _appMark = new AppMark();
        _lblAppName = new Label
        {
            Text = "BIOSAnything",
            Font = new Font(Ui.UIFont.FontFamily, 12F, FontStyle.Bold),
            ForeColor = Ui.TextHi,
            BackColor = Color.Transparent,
            AutoSize = true,
            UseMnemonic = false,
        };
        _filePill = new FilePill { Visible = false };
        _lblPlatform = new Label
        {
            Text = "",
            Font = Ui.SmallFont,
            ForeColor = Ui.Muted,
            BackColor = Color.Transparent,
            AutoSize = false,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            UseMnemonic = false,
            Visible = false,
        };
        _btnTheme = new UiButton
        {
            Variant = UiButtonVariant.Ghost,
            AutoFit = true,
            TabStop = true,
        };
        _btnTheme.Click += (_, _) => ToggleTheme();

        _lblVersion = new Label
        {
            Text = "v1.0 · .NET 9 · offline",
            Font = Ui.SmallFont,
            ForeColor = Ui.Dim,
            BackColor = Color.Transparent,
            AutoSize = false,
            TextAlign = ContentAlignment.MiddleRight,
            UseMnemonic = false,
        };

        _topBar.Controls.AddRange([_appMark, _lblAppName, _filePill, _lblPlatform, _btnTheme, _lblVersion]);
        _topBar.Resize += (_, _) => LayoutTopBar();
    }

    private void UpdateThemeButton()
    {
        if (_btnTheme == null) return;
        _btnTheme.Glyph = ThemeManager.IsDark ? "sun" : "moon";
        _btnTheme.Text = ThemeManager.IsDark ? "Light" : "Dark";
        _btnTheme.AccessibleName = ThemeManager.IsDark ? "Switch to light colour scheme" : "Switch to dark colour scheme";
        UiTip.Set(_btnTheme, "Switch colour scheme (Ctrl+Shift+L)");
    }

    private void LayoutTopBar()
    {
        if (_topBar == null || _appMark == null || _lblAppName == null || _btnTheme == null || _lblVersion == null) return;
        int h = _topBar.Height;
        _appMark.Location = new Point(Px(16), (h - _appMark.Height) / 2);
        int x = _appMark.Right + Px(10);
        _lblAppName.Location = new Point(x, (h - _lblAppName.Height) / 2);
        x = _lblAppName.Right + Px(16);

        // NB: use Text, not Visible — Control.Visible is false while the form is not shown yet, and the re-themed
        // shell is built before Show(); checking Visible left the pill at (0,0) overlapping the app mark.
        if (_filePill != null && _filePill.Text.Length > 0)
        {
            _filePill.Location = new Point(x, (h - _filePill.Height) / 2);
            x = _filePill.Right + Px(10);
        }

        int right = _topBar.ClientSize.Width - Px(16);
        _lblVersion.SetBounds(Math.Max(0, right - Px(200)), 0, Px(200), h);
        int themeX = Math.Max(x, _lblVersion.Left - Px(12) - _btnTheme.Width);
        _btnTheme.Location = new Point(themeX, (h - _btnTheme.Height) / 2);

        if (_lblPlatform != null)
        {
            int platW = Math.Max(0, themeX - Px(12) - x);
            _lblPlatform.Visible = _lblPlatform.Text.Length > 0 && platW > 40;
            _lblPlatform.SetBounds(x, 0, platW, h);
        }
    }

    private void BuildActionBar()
    {
        _actionBar = new Panel { Dock = DockStyle.Top, Height = Px(48), BackColor = Ui.Bar };
        _actionBar.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Border);
            e.Graphics.DrawLine(pen, 0, _actionBar.Height - 1, _actionBar.Width, _actionBar.Height - 1);
        };

        _toolbarFlow = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            AutoScroll = false,
            BackColor = Ui.Bar,
            Padding = new Padding(Px(8), Px(7), 0, 0),
            Margin = Padding.Empty,
        };

        _btnOpen = MakeToolButton("Open ROM", "folder", "Open any UEFI or Legacy BIOS file (Ctrl+O)", "Open BIOS ROM file", OpenRomDialog, UiButtonVariant.Primary);
        _btnUnwrap = MakeToolButton("Unwrap Capsule", "unwrap", "Extract raw flash payload from vendor capsule/wrapper", "Unwrap vendor capsule to raw ROM", UnwrapToFile);
        _btnSave = MakeToolButton("Save ROM", "save", "Rebuild, verify, and save modified ROM (Ctrl+S)", "Save ROM", OpenSaveDialog);
        _btnExportSetupVar = MakeToolButton("Export setup_var", "terminal", "Export zero-flash setup_var_cv / RU.efi script", "Export setup_var script", ExportSetupVar);
        _btnChangelog = MakeToolButton("Changelog", "doc", "Export modification changelog (.md)", "Export changelog", ExportChangelog);
        _btnUndo = MakeToolButton("Undo", "undo", "Undo last queued modification (Ctrl+Z)", "Undo last modification", UndoLast);
        _btnSearch = MakeToolButton("Search", "search", "Focus search in current workspace (Ctrl+F)", "Focus search", FocusActiveSearch);

        _btnUnwrap.Enabled = false;
        _btnSave.Enabled = false;
        _btnExportSetupVar.Enabled = false;
        _btnChangelog.Enabled = false;
        _btnUndo.Enabled = false;
        _btnSearch.Enabled = false;

        Control[] items =
        [
            _btnOpen, _btnUnwrap, _btnSave, ToolSep(),
            _btnExportSetupVar, _btnChangelog, _btnUndo, ToolSep(),
            _btnSearch,
        ];
        _toolbarFlow.Controls.AddRange(items);

        _auditPill = new UiChip
        {
            Kind = UiChipKind.Neutral,
            Label = "No ROM loaded",
            AutoFit = true,
            Cursor = Cursors.Hand,
            AccessibleName = "Security audit status",
        };
        UiTip.Set(_auditPill, "Security audit summary — click to open the Dashboard");
        _auditPill.Click += (_, _) => { if (_session != null) SwitchTab(0); };

        _pillHost = new Panel { Dock = DockStyle.Right, Width = Px(180), BackColor = Ui.Bar };
        _pillHost.Controls.Add(_auditPill);
        _pillHost.Resize += (_, _) => PositionAuditPill();

        _actionBar.Controls.Add(_toolbarFlow);
        _actionBar.Controls.Add(_pillHost);
        _toolbarFlow.BringToFront();
    }

    private UiButton MakeToolButton(string text, string glyph, string tip, string a11y, Action onClick, UiButtonVariant variant = UiButtonVariant.Secondary)
    {
        var b = new UiButton
        {
            Text = text,
            Glyph = glyph,
            Variant = variant,
            AutoFit = true,
            Margin = new Padding(0, 0, Px(6), 0),
            AccessibleName = a11y,
        };
        UiTip.Set(b, tip);
        b.Click += (_, _) => onClick();
        return b;
    }

    private Control ToolSep() => new Panel
    {
        Width = Px(1),
        Height = Px(22),
        BackColor = Ui.Border,
        Margin = new Padding(Px(4), Px(6), Px(10), 0),
    };

    private void PositionAuditPill()
    {
        if (_pillHost == null || _auditPill == null) return;
        int w = _auditPill.Width + Px(32);
        if (_pillHost.Width != w) _pillHost.Width = w;
        _auditPill.Location = new Point(_pillHost.Width - _auditPill.Width - Px(16), Math.Max(0, (_pillHost.Height - _auditPill.Height) / 2));
    }

    private void BuildBody()
    {
        _body = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bg };

        _navRail = new Panel { Dock = DockStyle.Left, Width = UiScale.Px(this, UiMetrics.NavRailWidth), BackColor = Ui.Bar };
        _navRail.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Border);
            e.Graphics.DrawLine(pen, _navRail.Width - 1, 0, _navRail.Width - 1, _navRail.Height);
        };

        _navHost = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bar, Padding = new Padding(0, Px(12), 0, 0) };
        _navButtons = new UiNavButton[6];
        for (int i = 5; i >= 0; i--)
        {
            int idx = i;
            var b = new UiNavButton
            {
                Label = NavNames[i],
                Glyph = NavGlyphs[i],
                Dock = DockStyle.Top,
                Height = UiScale.Px(this, UiMetrics.NavItemHeight),
                Margin = Padding.Empty,
            };
            b.Click += (_, _) => { if (_session != null) SwitchTab(idx); };
            _navButtons[i] = b;
            _navHost.Controls.Add(b);
        }

        _lblRailHint = new Label
        {
            Dock = DockStyle.Bottom,
            Height = Px(58),
            Text = "Ctrl+O Open · Ctrl+F Search\nCtrl+Z Undo · Ctrl+Shift+L Theme",
            Font = Ui.SmallFont,
            ForeColor = Ui.Dim,
            BackColor = Ui.Bar,
            TextAlign = ContentAlignment.MiddleCenter,
            UseMnemonic = false,
        };
        _navRail.Controls.Add(_navHost);
        _navRail.Controls.Add(_lblRailHint);

        _contentHost = new Panel { Dock = DockStyle.Fill, BackColor = Ui.Bg, Font = Ui.UIFont };

        _body.Controls.Add(_contentHost);
        _body.Controls.Add(_navRail);
        _contentHost.BringToFront();
    }

    private void BuildEmptyStateAndViews()
    {
        _emptyState = new UiEmptyState
        {
            Dock = DockStyle.Fill,
            Heading = "Open a BIOS file to get started",
            Description = "Supports .CAP / .ROM / .BIN / .FD — AMI Aptio IV/V, AMIBIOS 8, AMD, Insyde",
            ActionText = "Open ROM…",
            ActionGlyph = "folder",
            Glyph = "chip",
        };
        _emptyState.ActionButton.AccessibleName = "Open BIOS ROM file";
        UiTip.Set(_emptyState.ActionButton, "Open any UEFI or Legacy BIOS file (Ctrl+O)");
        _emptyState.ActionClick += (_, _) => OpenRomDialog();
        _contentHost!.Controls.Add(_emptyState);

        CreateViews();
        _emptyState.BringToFront();
    }

    private void CreateViews()
    {
        _dashboardView = new DashboardView();
        _setupView = new SetupEditorView();
        _treeView = new FirmwareTreeView();
        _recipesView = new RecipesView();
        _hardwareView = new HardwareTablesView();
        _customizeView = new CustomizeView();
        _views = [_dashboardView, _setupView, _treeView, _recipesView, _hardwareView, _customizeView];
        foreach (var v in _views)
        {
            // Give each view its own font property so parent font-change cascades cannot reach into the view tree
            // (WinForms SplitContainers repaint during such cascades — costly and fragile while tearing down for a theme switch).
            v.Font = Ui.UIFont;
            v.Dock = DockStyle.Fill;
            v.Visible = false;
            _contentHost!.Controls.Add(v);
        }
        WireViewEvents();
    }

    private void BuildStatusBar()
    {
        _statusBar = new Panel { Dock = DockStyle.Bottom, Height = Px(30), BackColor = Ui.Bar };
        _statusBar.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Border);
            e.Graphics.DrawLine(pen, 0, 0, _statusBar.Width, 0);
        };

        _lblStatus = new Label
        {
            Dock = DockStyle.Fill,
            AutoEllipsis = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Ui.Muted,
            BackColor = Color.Transparent,
            Font = Ui.SmallFont,
            Padding = new Padding(Px(12), 0, Px(8), 0),
            UseMnemonic = false,
            Text = _statusText,
        };
        UiTip.Set(_lblStatus, _statusText);

        _statusRight = new FlowLayoutPanel
        {
            Dock = DockStyle.Right,
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Ui.Bar,
            Padding = new Padding(0, 0, Px(12), 0),
            Margin = Padding.Empty,
        };

        _pbBusy = new ProgressBar
        {
            Style = ProgressBarStyle.Marquee,
            MarqueeAnimationSpeed = 24,
            Size = new Size(Px(96), Px(10)),
            Visible = false,
            Margin = new Padding(0, Px(10), Px(8), 0),
        };

        Color itemColor = Ui.Muted;
        Font f = Ui.SmallFont;
        _lblRecipes = new Label
        {
            AutoSize = true,
            BackColor = Color.Transparent,
            Font = f,
            ForeColor = _recipeColor,
            Text = _recipeText,
            Cursor = Cursors.Hand,
            UseMnemonic = false,
        };
        UiTip.Set(_lblRecipes, "Mod recipes evaluated for this ROM (applicable / total). Click to open Patch Studio.");
        _lblRecipes.Click += (_, _) => { if (_session != null) SwitchTab(3); };

        _lblFamily = new Label { AutoSize = true, BackColor = Color.Transparent, Font = f, ForeColor = itemColor, Text = _familyText, UseMnemonic = false };
        _lblSize = new Label { AutoSize = true, BackColor = Color.Transparent, Font = f, ForeColor = Ui.Dim, Text = _sizeText, UseMnemonic = false };
        _dot1 = new Label { AutoSize = true, BackColor = Color.Transparent, Font = f, ForeColor = Ui.Dim, Text = "·", UseMnemonic = false };
        _dot2 = new Label { AutoSize = true, BackColor = Color.Transparent, Font = f, ForeColor = Ui.Dim, Text = "·", UseMnemonic = false };

        int top = Math.Max(0, (_statusBar.Height - _lblRecipes.PreferredHeight) / 2);
        var itemMargin = new Padding(0, top, 0, 0);
        _lblRecipes.Margin = itemMargin;
        _lblFamily.Margin = itemMargin;
        _lblSize.Margin = itemMargin;
        _dot1.Margin = new Padding(Px(8), top, Px(8), 0);
        _dot2.Margin = new Padding(Px(8), top, Px(8), 0);

        _statusRight.Controls.AddRange([_pbBusy, _lblRecipes, _dot1, _lblFamily, _dot2, _lblSize]);

        _statusBar.Controls.Add(_lblStatus);
        _statusBar.Controls.Add(_statusRight);
        _lblStatus.BringToFront();
    }

    private void ApplyStatusRight()
    {
        if (_lblRecipes != null)
        {
            _lblRecipes.Text = _recipeText;
            _lblRecipes.ForeColor = _recipeColor;
            _lblRecipes.Visible = _recipeText.Length > 0;
        }
        if (_lblFamily != null) { _lblFamily.Text = _familyText; _lblFamily.Visible = _familyText.Length > 0; }
        if (_lblSize != null) { _lblSize.Text = _sizeText; _lblSize.Visible = _sizeText.Length > 0; }
        if (_dot1 != null) _dot1.Visible = _lblRecipes is { Visible: true } && _lblFamily is { Visible: true };
        if (_dot2 != null) _dot2.Visible = _lblFamily is { Visible: true } && _lblSize is { Visible: true };
        if (_lblStatus != null) _lblStatus.Text = _statusText;
        _statusRight?.PerformLayout();
    }

    private void UpdateFileInfo()
    {
        if (_filePill == null || _lblPlatform == null) return;
        if (_session == null)
        {
            _filePill.Visible = false;
            _lblPlatform.Visible = false;
            return;
        }
        _filePill.Visible = true;
        _filePill.SetPath(_session.FilePath);
        _lblPlatform.Text = _familyText.Length > 0 ? _familyText : DashboardView.FormatFamilyName(_session.Image.Family);
        _lblPlatform.Visible = true;
        LayoutTopBar();
    }

    private void WireViewEvents()
    {
        if (_dashboardView != null)
        {
            _dashboardView.NavigateToTab += SwitchTab;
            _dashboardView.RequestUnwrap += UnwrapToFile;
            _dashboardView.RequestEditBootLogo += () => { SwitchTab(5); _customizeView?.OpenBootLogos(); };
            _dashboardView.RequestOpenRecipe += ids => { SwitchTab(3); _recipesView?.SelectRecipeByIds(ids); };
            _dashboardView.RequestGlobalSearch += () => { SwitchTab(2); _treeView?.FocusGlobalSearch(); };
            _dashboardView.RequestGpuTool += () =>
            {
                using var dlg = new GpuVbiosDialog();
                dlg.ShowDialog(this);
                if (dlg.WrittenPath != null) SetStatus($"GPU VBIOS written -> {dlg.WrittenPath}");
            };
            _dashboardView.StatusMessage += SetStatus;
        }
        if (_setupView != null) _setupView.StatusMessage += SetStatus;
        if (_treeView != null) _treeView.StatusMessage += SetStatus;
        if (_recipesView != null)
        {
            _recipesView.StatusMessage += SetStatus;
            _recipesView.RecipeCountsChanged += SetRecipeCounts;
        }
        if (_hardwareView != null) _hardwareView.StatusMessage += SetStatus;
        if (_customizeView != null) _customizeView.StatusMessage += SetStatus;
    }

    private void BindViews(StudioSession session)
    {
        _dashboardView?.Bind(session);
        _setupView?.Bind(session);
        _treeView?.Bind(session);
        _recipesView?.Bind(session);
        _hardwareView?.Bind(session);
        _customizeView?.Bind(session);
    }

    private void WireFormEvents()
    {
        KeyDown += OnShellKeyDown;

        DragEnter += (_, e) =>
        {
            if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
                e.Effect = DragDropEffects.Copy;
        };
        DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0 && File.Exists(files[0]))
                OpenRomAsync(files[0]);
        };

        FormClosing += (_, e) =>
        {
            if (_skipClosePrompt) return;
            if (_session is { HasPendingChanges: true })
            {
                var r = MessageBox.Show(this,
                    $"You have {_session.TotalPendingCount} unsaved modification(s) queued for '{_session.FileName}'.\nExit without saving?",
                    "Unsaved Changes", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (r != DialogResult.Yes) e.Cancel = true;
            }
        };
        FormClosed += (_, _) =>
        {
            if (_session != null) _session.ChangesUpdated -= OnSessionChangesUpdated;
            DisposeViews();
        };
    }

    // ================= Theme switching =================

    private void ToggleTheme()
    {
        if (_replacing || IsDisposed || Disposing) return;
        _replacing = true;
        ThemeManager.Set(!ThemeManager.IsDark);
        try
        {
            if (_session == null)
            {
                // Same controls/tree, new palette: swap the background of the chrome in place by rebuilding only
                // the lightweight empty-state shell (no views exist yet, session == null).
                RebuildEmptyShell();
                return;
            }

            // Recreate the shell window against the same StudioSession (views re-bind to the cached evaluations,
            // nothing is re-read from disk). A fresh window avoids tearing down live WinForms handle trees in place.
            Rectangle bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            var replacement = new MainShellForm(_session, _activeTab, _statusText, _familyText, _sizeText,
                _recipeText, _recipeColor, bounds, WindowState);
            replacement.Show();
            replacement.Activate();
            BeginInvoke(new Action(() =>
            {
                _skipClosePrompt = true;
                Close();
            }));
        }
        catch (Exception ex)
        {
            _replacing = false;
            SetStatus("Theme switch failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Empty-state theme switch (no ROM loaded yet): closes and re-opens the empty shell as a fresh window
    /// (there is no session to carry over; shown on the new page after re-creating the shell).
    /// </summary>
    private void RebuildEmptyShell()
    {
        Rectangle bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        var replacement = new MainShellForm(bounds, WindowState);
        replacement.Show();
        replacement.Activate();
        BeginInvoke(new Action(() =>
        {
            _skipClosePrompt = true;
            Close();
        }));
    }

    /// <summary>Internal ctor for an empty-state theme switch (fresh shell, no ROM).</summary>
    internal MainShellForm(Rectangle bounds, FormWindowState windowState)
        : this(null, null, 0, "", "", "", "", default)
    {
        StartPosition = FormStartPosition.Manual;
        if (bounds.Width > 200 && bounds.Height > 200) Bounds = bounds;
        if (windowState == FormWindowState.Maximized) WindowState = FormWindowState.Maximized;
    }

    private void DisposeViews()
    {
        var views = _views;
        _views = [];
        _dashboardView = null;
        _setupView = null;
        _treeView = null;
        _recipesView = null;
        _hardwareView = null;
        _customizeView = null;
        foreach (var v in views)
        {
            try { if (!v.IsDisposed) v.Dispose(); } catch { /* form teardown must never throw */ }
        }
    }

    // ================= Navigation & empty state =================

    private void ShowEmptyState()
    {
        if (_emptyState != null)
        {
            _emptyState.Visible = true;
            _emptyState.BringToFront();
        }
        foreach (var v in _views) v.Visible = false;
        _activeTab = -1;
        UpdateNavState();
    }

    private void UpdateNavState()
    {
        bool hasRom = _session != null;
        for (int i = 0; i < _navButtons.Length; i++)
        {
            var b = _navButtons[i];
            b.Dimmed = !hasRom;
            b.Selected = hasRom && i == _activeTab;
            UiTip.Set(b, hasRom ? $"{NavNames[i]} (Ctrl+{i + 1})" : "Open a ROM first");
        }
    }

    private void SwitchTab(int idx)
    {
        if (_session == null || idx < 0 || idx >= _views.Length) return;
        _activeTab = idx;
        if (_emptyState != null) _emptyState.Visible = false;
        for (int i = 0; i < _views.Length; i++)
        {
            _views[i].Visible = i == idx;
            if (i == idx) _views[i].BringToFront();
        }
        UpdateNavState();
        if (_navButtons.Length > idx) _navButtons[idx].Invalidate();
    }

    // ================= Loading & workspace binding =================

    private void OpenRomDialog()
    {
        if (_loading) return;
        using var dlg = new OpenFileDialog
        {
            Title = "Open BIOS / UEFI Firmware Image",
            Filter = "All Firmware Files (*.*)|*.*|Common BIOS Images (*.rom;*.bin;*.cap;*.fd;*.wph;*.pfs;*.hdr;*.fl1;*.fl2;*.bio)|*.rom;*.bin;*.cap;*.fd;*.wph;*.pfs;*.hdr;*.fl1;*.fl2;*.bio",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        OpenRomAsync(dlg.FileName);
    }

    private async void OpenRomAsync(string path, bool skipDirtyPrompt = false, string? postLoadStatus = null)
    {
        if (_loading || IsDisposed || Disposing) return;
        // Prompt about unsaved edits here (not only in OpenRomDialog) so drag-and-drop, explicit
        // same-path Open and any other caller cannot silently discard a dirty session. The internal
        // save/reload path passes skipDirtyPrompt: true.
        if (!skipDirtyPrompt && _session is { HasPendingChanges: true })
        {
            var r = MessageBox.Show(this,
                $"Discard {_session.TotalPendingCount} unsaved edit(s) on '{_session.FileName}' and load '{Path.GetFileName(path)}'?",
                "Switch Firmware Image", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
            if (r != DialogResult.Yes) return;
        }
        _loading = true;
        SetBusy(true);
        UseWaitCursor = true;
        SetStatus($"Loading {Path.GetFileName(path)}…");

        try
        {
            var loaded = await Task.Run(() =>
                StudioSession.LoadFromFile(path, msg => SetStatus(msg)));

            if (IsDisposed || Disposing) return;
            if (_session != null) _session.ChangesUpdated -= OnSessionChangesUpdated;
            _session = loaded;
            _session.ChangesUpdated += OnSessionChangesUpdated;

            DialogDir.RomPath = path;
            DialogDir.RomDir = Path.GetDirectoryName(path) ?? "";

            BindViews(loaded);

            _familyText = DashboardView.FormatFamilyName(loaded.Image.Family);
            _sizeText = StudioSession.FormatBytes(loaded.OriginalFileBytes.Length);
            _recipeText = "Recipes: evaluating…";
            _recipeColor = Ui.Muted;

            UpdateFileInfo();
            UpdateToolbarAndBadges();
            ApplyStatusRight();
            _activeTab = -1;
            SwitchTab(0);
            UpdateNavState();

            SetStatus(postLoadStatus ?? $"Loaded {loaded.FileName} ({loaded.Image.Family}) in {loaded.LoadElapsedMs} ms — {loaded.TotalNodeCount:N0} nodes, {loaded.Image.Setup?.AllQuestions.Count ?? 0:N0} setup items, {loaded.Microcodes.Count} microcode, {loaded.ImageSlots.Count} image slot(s).");
        }
        catch (Exception ex)
        {
            if (IsDisposed || Disposing) return;
            SetStatus("Failed to open ROM: " + ex.Message);
            MessageBox.Show(this, $"Could not load '{Path.GetFileName(path)}':\n\n{ex.Message}",
                "Open Firmware Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            if (!IsDisposed && !Disposing)
            {
                _loading = false;
                SetBusy(false);
                UseWaitCursor = false;
            }
        }
    }

    private void SetBusy(bool busy)
    {
        if (_pbBusy != null) _pbBusy.Visible = busy;
        if (_btnOpen != null) _btnOpen.Enabled = !busy;
    }

    private void OnSessionChangesUpdated()
    {
        if (IsDisposed || Disposing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(OnSessionChangesUpdated); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        UpdateToolbarAndBadges();
        _setupView?.RefreshPendingEdits();
    }

    private void UpdateToolbarAndBadges()
    {
        if (_btnSave == null || _btnOpen == null || _btnUnwrap == null || _btnExportSetupVar == null ||
            _btnChangelog == null || _btnUndo == null || _btnSearch == null || _auditPill == null) return;

        if (_session == null)
        {
            Text = "BIOSAnything — Universal BIOS Editor";
            _btnOpen.Variant = UiButtonVariant.Primary;
            _btnUnwrap.Enabled = false;
            _btnSave.Enabled = false;
            _btnSave.Text = "Save ROM";
            _btnSave.AccessibleName = "Save ROM";
            _btnExportSetupVar.Enabled = false;
            _btnChangelog.Enabled = false;
            _btnUndo.Enabled = false;
            _btnSearch.Enabled = false;
            SetAuditPill(UiChipKind.Neutral, "No ROM loaded");
            return;
        }

        int pending = _session.TotalPendingCount;
        Text = pending > 0
            ? $"BIOSAnything — {_session.FileName}  [{pending} edit(s) pending]"
            : $"BIOSAnything — {_session.FileName}  —  {DashboardView.FormatFamilyName(_session.Image.Family)}";

        _btnOpen.Variant = UiButtonVariant.Secondary;
        _btnUnwrap.Enabled = _session.IsWrapped;
        _btnSave.Enabled = true;
        _btnSave.Text = pending > 0 ? $"Save ROM ({pending})" : "Save ROM";
        _btnSave.AccessibleName = _btnSave.Text;
        _btnExportSetupVar.Enabled = _session.Image.Setup != null;
        _btnChangelog.Enabled = true;
        _btnUndo.Enabled = pending > 0;
        _btnSearch.Enabled = true;
        UiTip.Set(_btnSave, pending > 0
            ? $"Rebuild, verify, and save {pending} queued modification(s) (Ctrl+S)"
            : "Rebuild, verify, and save modified ROM (Ctrl+S)");

        // Live Security Audit Pill (same wording/logic as v1: green / amber / red)
        var sec = _session.Security;
        if (sec.HasBrickRisk)
        {
            string tag = sec.BootGuard.Profile is BootGuardProfile.Verified or BootGuardProfile.VerifiedAndMeasured
                or BootGuardProfile.ForceVerified or BootGuardProfile.ForceVerifiedAndMeasured or BootGuardProfile.Provisioned
                ? $"BRICK RISK: BootGuard ({sec.BootGuard.Profile})"
                : sec.AmdPsbSigned ? "BRICK RISK: AMD PSB Signed"
                : "BRICK RISK: Critical Security Lock";
            SetAuditPill(UiChipKind.Danger, tag);
        }
        else if (sec.HighestSeverity >= SecuritySeverity.Warning)
        {
            SetAuditPill(UiChipKind.Warning, $"AUDIT WARN ({sec.Findings.Count} finding(s))");
        }
        else
        {
            SetAuditPill(UiChipKind.Success, "AUDIT SAFE • No Lock Risks");
        }
    }

    private void SetAuditPill(UiChipKind kind, string label)
    {
        if (_auditPill == null) return;
        _auditPill.Kind = kind;
        _auditPill.Label = label;
        _auditPill.AccessibleName = "Security audit: " + label;
        PositionAuditPill();
    }

    // ================= Toolbar / keyboard actions =================

    private void UnwrapToFile()
    {
        if (_session == null || !_session.IsWrapped) return;
        using var dlg = new SaveFileDialog
        {
            Title = $"Save Unwrapped Raw Flash Payload ({_session.Detection.Container.WrapperKind})",
            FileName = Path.GetFileNameWithoutExtension(_session.FileName) + ".unwrapped.bin",
            Filter = "Raw ROM / SPI Dump (*.bin;*.rom)|*.bin;*.rom|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            File.WriteAllBytes(dlg.FileName, _session.Detection.Unwrap.Payload);
            SetStatus($"Unwrapped {_session.Detection.Container.WrapperKind} -> saved {_session.Detection.Unwrap.Payload.Length:N0} B raw image to {Path.GetFileName(dlg.FileName)}.");
        }
        catch (Exception ex)
        {
            SetStatus("Unwrap export failed: " + ex.Message);
            MessageBox.Show(this, "Could not save the unwrapped image:" + Environment.NewLine + Environment.NewLine + ex.Message,
                "Unwrap Export Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OpenSaveDialog()
    {
        if (_session == null) return;
        using var dlg = new SaveRomDialog(_session);
        if (dlg.ShowDialog(this) == DialogResult.OK && !string.IsNullOrEmpty(dlg.SavedFilePath))
        {
            string extra = !string.IsNullOrEmpty(dlg.WrittenRecoverySheetPath)
                ? $" + {Path.GetFileName(dlg.WrittenRecoverySheetPath)}"
                : "";
            // Auto-reload the session from the newly written ROM so tree offsets, checksums,
            // and Setup defaults stay 100% consistent with what is on disk.
            OpenRomAsync(dlg.SavedFilePath, skipDirtyPrompt: true,
                postLoadStatus: $"Saved & reloaded verified firmware image: {dlg.SavedFilePath}{extra}.");
        }
    }

    private void ExportSetupVar()
    {
        if (_session == null) return;
        using var dlg = new SaveFileDialog
        {
            Title = "Export setup_var_cv / RU.efi Runtime Script",
            FileName = Path.GetFileNameWithoutExtension(_session.FileName) + "_setup_var.txt",
            Filter = "Script / Text (*.txt;*.nsh)|*.txt;*.nsh|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            File.WriteAllText(dlg.FileName, _session.ExportSetupVarScript(), Encoding.UTF8);
            SetStatus($"Exported setup_var script to {Path.GetFileName(dlg.FileName)}.");
        }
        catch (Exception ex)
        {
            SetStatus("Export setup_var script failed: " + ex.Message);
            MessageBox.Show(this, "Could not export the setup_var script:" + Environment.NewLine + Environment.NewLine + ex.Message,
                "Export Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExportChangelog()
    {
        if (_session == null) return;
        using var dlg = new SaveFileDialog
        {
            Title = "Export Modification Changelog",
            FileName = Path.GetFileNameWithoutExtension(_session.FileName) + "_changelog.md",
            Filter = "Markdown (*.md)|*.md|Text (*.txt)|*.txt|All files (*.*)|*.*",
            InitialDirectory = DialogDir.Pick(),
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            File.WriteAllText(dlg.FileName, _session.ExportChangelogMarkdown(), Encoding.UTF8);
            SetStatus($"Exported changelog to {Path.GetFileName(dlg.FileName)}.");
        }
        catch (Exception ex)
        {
            SetStatus("Export changelog failed: " + ex.Message);
            MessageBox.Show(this, "Could not export the changelog:" + Environment.NewLine + Environment.NewLine + ex.Message,
                "Export Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void UndoLast()
    {
        if (_session == null) return;
        if (_session.UndoLast(out string msg))
            SetStatus(msg);
        else
            SetStatus("Nothing to undo.");
    }

    private void FocusActiveSearch()
    {
        if (_session == null) return;
        if (_activeTab == 1) _setupView?.FocusSearch();
        else if (_activeTab == 2) _treeView?.FocusSearch();
        else if (_activeTab == 3) _recipesView?.FocusSearch();
        else
        {
            SwitchTab(1);
            _setupView?.FocusSearch();
        }
    }

    private void OnShellKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.Shift && e.KeyCode == Keys.L) { e.Handled = true; e.SuppressKeyPress = true; ToggleTheme(); }
        else if (e.KeyCode == Keys.F1) { e.Handled = true; e.SuppressKeyPress = true; ShowShortcutsDialog(); }
        else if (e.Control && e.KeyCode == Keys.O) { e.Handled = true; e.SuppressKeyPress = true; OpenRomDialog(); }
        else if (e.Control && e.KeyCode == Keys.S) { e.Handled = true; e.SuppressKeyPress = true; OpenSaveDialog(); }
        else if (e.Control && e.KeyCode == Keys.Z)
        {
            // QC F1: KeyPreview routes Ctrl+Z here before the focused text field can run its native undo.
            // When an editable text control has focus, let it handle Ctrl+Z itself instead of silently undoing
            // the last queued firmware edit while the user only meant to undo their typing.
            if (IsEditableTextFocus(FocusedControl())) return;
            e.Handled = true;
            e.SuppressKeyPress = true;
            UndoLast();
        }
        else if (e.Control && e.Shift && e.KeyCode == Keys.F)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            if (_session != null) { SwitchTab(2); _treeView?.FocusGlobalSearch(); }
        }
        else if (e.Control && e.KeyCode == Keys.F) { e.Handled = true; e.SuppressKeyPress = true; FocusActiveSearch(); }
        else if (e.Control && e.KeyCode >= Keys.D1 && e.KeyCode <= Keys.D6)
        {
            e.Handled = true;
            e.SuppressKeyPress = true;
            SwitchTab(e.KeyCode - Keys.D1);
        }
    }

    /// <summary>Innermost focused control on this form (walks container-control active chains, e.g. a view's TextBox).</summary>
    private Control? FocusedControl()
    {
        Control? c = ActiveControl;
        while (c is ContainerControl cc && cc.ActiveControl != null && !ReferenceEquals(cc.ActiveControl, c))
            c = cc.ActiveControl;
        return c;
    }

    /// <summary>True when <paramref name="c"/> is a text field with its own native undo (Ctrl+Z) handling.</summary>
    private static bool IsEditableTextFocus(Control? c) =>
        c switch
        {
            TextBoxBase tb => !tb.ReadOnly,
            ComboBox cb => cb.DropDownStyle != ComboBoxStyle.DropDownList,
            _ => false,
        };

    private void ShowShortcutsDialog()
    {
        using var dlg = new Form
        {
            Text = "Keyboard shortcuts",
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false,
            MinimizeBox = false,
            ShowInTaskbar = false,
            StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(480, 392),
            KeyPreview = true,
        };
        Ui.DarkForm(dlg);

        var header = new Panel { Dock = DockStyle.Top, Height = 60, BackColor = Ui.Bar };
        header.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Border);
            e.Graphics.DrawLine(pen, 0, header.Height - 1, header.Width, header.Height - 1);
        };
        header.Controls.Add(new Label
        {
            Text = "Keyboard shortcuts",
            Font = new Font(Ui.UIFont.FontFamily, 13F, FontStyle.Bold),
            ForeColor = Ui.TextHi,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(20, 10),
            UseMnemonic = false,
        });
        header.Controls.Add(new Label
        {
            Text = "Work faster without leaving the keyboard.",
            Font = Ui.SmallFont,
            ForeColor = Ui.Muted,
            BackColor = Color.Transparent,
            AutoSize = true,
            Location = new Point(21, 36),
            UseMnemonic = false,
        });

        (string Keys, string What)[] rows =
        [
            ("Ctrl+O", "Open BIOS ROM file"),
            ("Ctrl+S", "Save ROM (rebuild, verify, write)"),
            ("Ctrl+Z", "Undo last queued modification"),
            ("Ctrl+F", "Focus search in the current view"),
            ("Ctrl+Shift+F", "Global ROM search (Firmware Tree)"),
            ("Ctrl+1 … Ctrl+6", "Switch workspace page"),
            ("Ctrl+Shift+L", "Toggle dark / light colour scheme"),
            ("F1", "Show this shortcut list"),
        ];
        var body = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = rows.Length,
            BackColor = Ui.Bg,
            Padding = new Padding(20, 14, 20, 10),
        };
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 150));
        body.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        for (int i = 0; i < rows.Length; i++)
        {
            body.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / rows.Length));
            body.Controls.Add(new Label
            {
                Text = rows[i].Keys,
                Font = Ui.MonoFont,
                ForeColor = Ui.TextHi,
                BackColor = Color.Transparent,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 4, 8, 4),
                UseMnemonic = false,
            }, 0, i);
            body.Controls.Add(new Label
            {
                Text = rows[i].What,
                Font = Ui.UIFont,
                ForeColor = Ui.Muted,
                BackColor = Color.Transparent,
                AutoSize = true,
                Anchor = AnchorStyles.Left,
                Margin = new Padding(0, 3, 0, 4),
                UseMnemonic = false,
            }, 1, i);
        }

        var footer = new Panel { Dock = DockStyle.Bottom, Height = 60, BackColor = Ui.Bar };
        footer.Paint += (_, e) =>
        {
            using var pen = new Pen(Ui.Border);
            e.Graphics.DrawLine(pen, 0, 0, footer.Width, 0);
        };
        var close = new UiButton
        {
            Text = "Close",
            Variant = UiButtonVariant.Secondary,
            AutoFit = true,
            DialogResult = DialogResult.Cancel,
            AccessibleName = "Close keyboard shortcuts",
        };
        close.Click += (_, _) => dlg.Close();
        footer.Controls.Add(close);
        footer.Resize += (_, _) => close.Location = new Point(footer.Width - 20 - close.Width, (footer.Height - close.Height) / 2);
        dlg.Shown += (_, _) => close.Location = new Point(footer.Width - 20 - close.Width, (footer.Height - close.Height) / 2);

        dlg.Controls.Add(body);
        dlg.Controls.Add(footer);
        dlg.Controls.Add(header);
        body.BringToFront();
        dlg.CancelButton = close as IButtonControl;
        dlg.ShowDialog(this);
    }

    // ================= Status bar =================

    private void SetRecipeCounts(int applicable, int total)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => SetRecipeCounts(applicable, total)); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        _recipeText = total > 0 ? $"Recipes: {applicable} applicable / {total}" : "";
        _recipeColor = total > 0 && applicable > 0 ? Ui.Safe : Ui.Muted;
        ApplyStatusRight();
    }

    private void SetStatus(string msg)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(() => SetStatus(msg)); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        _statusText = msg ?? "";
        if (_lblStatus != null)
        {
            _lblStatus.Text = _statusText;
            UiTip.Set(_lblStatus, _statusText);
        }
    }

    // ================= Small shell-only custom controls =================

    private sealed class AppMark : Control
    {
        public AppMark()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            Size = new Size(32, 32);
            TabStop = false;
            AccessibleRole = AccessibleRole.Graphic;
            AccessibleName = "BIOSAnything";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(UiPaint.Backdrop(this));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Width - 1, Height - 1);
            using var path = Ui.RoundedPath(r, UiScale.Px(this, 8));
            using (var b = new SolidBrush(Ui.Accent)) g.FillPath(b, path);
            int icon = UiScale.Px(this, 20);
            UiIcons.Paint(g, "chip", new Rectangle((Width - icon) / 2, (Height - icon) / 2, icon, icon), Ui.OnAccent);
        }
    }

    private sealed class FilePill : Control
    {
        private string _path = "";

        public FilePill()
        {
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint |
                     ControlStyles.UserPaint | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
            Height = 28;
            Font = Ui.UIFont;
            TabStop = false;
            AccessibleRole = AccessibleRole.StaticText;
        }

        public void SetPath(string? path)
        {
            _path = path ?? "";
            string name = _path.Length == 0 ? "" : Path.GetFileName(_path);
            Text = name;
            AccessibleName = "Loaded ROM file: " + name;
            UiTip.Set(this, _path);
            int icon = UiScale.Px(this, 16);
            int textW = name.Length == 0 ? 0 : TextRenderer.MeasureText(name, Font, new Size(4000, 100),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix).Width;
            int w = UiScale.Px(this, 12) + icon + UiScale.Px(this, 7) + textW + UiScale.Px(this, 12);
            Width = Math.Clamp(w, UiScale.Px(this, 96), UiScale.Px(this, 420));
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(UiPaint.Backdrop(this));
            g.SmoothingMode = SmoothingMode.AntiAlias;
            var r = new Rectangle(0, 0, Math.Max(1, Width - 1), Math.Max(1, Height - 1));
            using var path = Ui.RoundedPath(r, Height / 2);
            using (var b = new SolidBrush(Ui.HoverBg)) g.FillPath(b, path);
            using (var pen = new Pen(Ui.Border)) g.DrawPath(pen, path);
            int icon = UiScale.Px(this, 16);
            UiIcons.Paint(g, "folder", new Rectangle(UiScale.Px(this, 11), (Height - icon) / 2, icon, icon), Ui.Muted);
            int tx = UiScale.Px(this, 11) + icon + UiScale.Px(this, 6);
            var tr = new Rectangle(tx, 0, Math.Max(0, Width - tx - UiScale.Px(this, 10)), Height);
            TextRenderer.DrawText(g, Text, Font, tr, Ui.Text,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        }
    }
}
