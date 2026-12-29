using System.Drawing;
using System.Drawing.Imaging;
using System.Reflection;
using System.Runtime.ExceptionServices;
using BiosStudio.App.Controls;
using BiosStudio.App.Dialogs;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.App.Views;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Core.Safety;
using BiosStudio.Engines.Legacy;
using BiosStudio.Engines.Uefi;

namespace BiosStudio.Tests;

/// <summary>
/// QC-fix regression tests (2026-12-29) for the WinForms App findings F1–F15:
/// meta-table/row disposal, gallery selection + thumbnail cache invalidation, guard-hit formatting,
/// mixed-recipe undo bookkeeping, remembered recipe parameters, setup history pollution,
/// preview bitmap lifetime after rebind, and persisted-theme lazy loading.
/// </summary>
public sealed class QcFix20261229AppTests
{
    private static readonly string SampleRom = RealFixtures.P(@"c8dh-zen1\stock_C8DH_5601.CAP");

    private static readonly object BootstrapGate = new();
    private static bool _bootstrapped;
    private static Lazy<StudioSession?>? _sampleSession;

    private static void EnsureBootstrapped()
    {
        lock (BootstrapGate)
        {
            if (_bootstrapped) return;
            _bootstrapped = true;
            CodecsBootstrap.RegisterAll(CodecRegistry.Default);
            UefiEngineBootstrap.Register(FirmwareEngineRegistry.Default);
            LegacyEngineBootstrap.Register(FirmwareEngineRegistry.Default);
        }
    }

    private static StudioSession? SampleSession()
    {
        _sampleSession ??= new Lazy<StudioSession?>(() =>
        {
            if (!File.Exists(SampleRom)) return null;
            EnsureBootstrapped();
            return StudioSession.LoadFromFile(SampleRom);
        });
        return _sampleSession.Value;
    }

    private static void RunSta(Action action)
    {
        Exception? err = null;
        var t = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { err = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.IsBackground = true;
        t.Start();
        if (!t.Join(TimeSpan.FromSeconds(120)))
            throw new AssertFailedException("STA test timed out after 120 s.");
        if (err != null) ExceptionDispatchInfo.Capture(err).Throw();
    }

    private static byte[] MakePng(Color c, int w = 8, int h = 8)
    {
        using var bmp = new Bitmap(w, h);
        using (var g = Graphics.FromImage(bmp)) g.Clear(c);
        using var ms = new MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        return ms.ToArray();
    }

    private static ImageSlot Slot(int index, byte[] png) => new()
    {
        Index = index,
        Format = ImageFormatKind.Png,
        Width = 8,
        Height = 8,
        ByteBudget = 4096,
        CompressedStreamBudget = 4096,
        Description = "slot " + index,
        OriginalImageBytes = png,
    };

    // F1 — UiMetaTable.ClearRows must dispose detached row labels (HWND/USER handle leak).
    [Fact]
    public void MetaTable_ClearRows_DisposesDetachedRowLabels()
    {
        RunSta(() =>
        {
            using var table = new UiMetaTable(100);
            var valueLabel = table.AddRow("Label", "value");
            var rows = table.Controls.Cast<Control>().ToList();
            Assert.Equal(2, rows.Count);

            table.ClearRows();
            Assert.Equal(0, table.Controls.Count);
            Assert.True(valueLabel.IsDisposed, "value label must be disposed by ClearRows");
            foreach (var row in rows)
                Assert.True(row.IsDisposed, "every detached row control must be disposed");
        });
    }

    // F11 — SetItems keeps the selected slot by identity, selects the first when it disappears, and
    // raises SelectionChanged when the resolved item changes even if the ordinal stays the same.
    [Fact]
    public void CustomGallery_SetItems_KeepsSelectedSlotIdentity_AndRaisesOnChange()
    {
        RunSta(() =>
        {
            using var gallery = new UiCustomGallery();
            int events = 0;
            gallery.SelectionChanged += (_, _) => events++;

            var s0 = Slot(0, MakePng(Color.Red));
            var s1 = Slot(1, MakePng(Color.Green));
            var s2 = Slot(2, MakePng(Color.Blue));
            gallery.SetItems(new[] { s0, s1, s2 });
            gallery.SelectSlot(1, raiseEvent: false);
            Assert.Equal(1, gallery.SelectedSlot?.Index ?? -1);

            events = 0;
            var s5 = Slot(5, MakePng(Color.Yellow));
            var s10 = Slot(10, MakePng(Color.Cyan));
            gallery.SetItems(new[] { s0, s5, s10 });
            Assert.Equal(0, gallery.SelectedSlot?.Index ?? -1, "removed selected slot must fall back to the first item, not the same ordinal");
            Assert.Equal(1, events, "selection change must raise SelectionChanged");

            // Selected slot still present by identity: selection is retained without an event.
            gallery.SelectSlot(5, raiseEvent: false);
            events = 0;
            gallery.SetItems(new[] { s0, s5, s10 });
            Assert.Equal(5, gallery.SelectedSlot?.Index ?? -1);
            Assert.Equal(0, events);

            // Different instance at the same slot index: still a selection change.
            var s5b = Slot(5, MakePng(Color.Orange));
            events = 0;
            gallery.SetItems(new[] { s0, s5b, s10 });
            Assert.Equal(5, gallery.SelectedSlot?.Index ?? -1);
            Assert.Equal(1, events, "replaced slot instance must raise SelectionChanged");
        });
    }

    // F8 — thumbnail cache must not survive a slot byte-array change / explicit cache clear.
    [Fact]
    public void CustomGallery_ThumbnailCache_InvalidatesWhenSlotBytesChangeOrCleared()
    {
        RunSta(() =>
        {
            using var gallery = new UiCustomGallery();
            var getThumb = typeof(UiCustomGallery).GetMethod("GetThumb", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var a = Slot(0, MakePng(Color.Red));
            gallery.SetItems(new[] { a });
            var t1 = getThumb.Invoke(gallery, new object[] { a, 64, 64 }) as Bitmap;
            Assert.NotNull(t1);

            var b = Slot(0, MakePng(Color.Lime));
            gallery.SetItems(new[] { b });
            var t2 = getThumb.Invoke(gallery, new object[] { b, 64, 64 }) as Bitmap;
            Assert.NotNull(t2);
            Assert.False(ReferenceEquals(t1, t2), "different slot bytes at the same index must not reuse the cached thumbnail");

            gallery.ClearThumbnailCache();
            var t3 = getThumb.Invoke(gallery, new object[] { b, 64, 64 }) as Bitmap;
            Assert.NotNull(t3);
            Assert.False(ReferenceEquals(t2, t3), "ClearThumbnailCache must evict cached thumbnails");
        });
    }

    // F15 — guard-hit summary must newline-separate exactly two hits (previously concatenated on one line).
    [Fact]
    public void ApplyRecipeDialog_FormatGuardHits_SeparatesExactlyTwoHits()
    {
        var mi = typeof(ApplyRecipeDialog).GetMethod("FormatGuardHits", BindingFlags.Static | BindingFlags.NonPublic)!;
        string Format(params SafetyGateHit[] hits) => (string)mi.Invoke(null, new object[] { hits.ToList() })!;

        SafetyGateHit Hit(int off, string zone, string edit) => new()
        {
            Edit = new SafetyEdit(off, 1, edit),
            Zone = new SafetyZone { Name = zone, Offset = off, Length = 4, Enforcement = SafetyEnforcement.Confirm },
            OverlapOffset = off,
            OverlapLength = 1,
            EffectiveEnforcement = SafetyEnforcement.Confirm,
        };

        string one = Format(Hit(0x10, "ZoneA", "editA"));
        Assert.DoesNotContain(Environment.NewLine, one);

        string two = Format(Hit(0x10, "ZoneA", "editA"), Hit(0x20, "ZoneB", "editB"));
        var twoLines = two.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, twoLines.Length, "two hits must be on two separate lines");
        Assert.Contains("editA", twoLines[0]);
        Assert.Contains("editB", twoLines[1]);
        Assert.DoesNotContain("more hit", two);

        string three = Format(Hit(0x10, "ZoneA", "editA"), Hit(0x20, "ZoneB", "editB"), Hit(0x30, "ZoneC", "editC"));
        Assert.Contains("… and 1 more", three);
    }

    // F5 — UndoLastSetupEdit on a mixed recipe record must also remove its queued non-setup operations.
    [Fact]
    public void StudioSession_UndoLastSetupEdit_RemovesMixedRecipeQueuedOperations()
    {
        if (!File.Exists(SampleRom)) return;
        EnsureBootstrapped();
        var session = StudioSession.LoadFromFile(SampleRom);
        var setup = session.Image.Setup;
        if (setup == null || !setup.CanEditDefaults) return;

        bool staged = false;
        foreach (var q in setup.AllQuestions)
        {
            if (q.VarRef == null || q.VarRef.IsLegacyCmos) continue;
            long cur = q.OptimalDefault ?? 0;
            long next = cur == 1 ? 0 : 1;
            if (setup.SetOptimalDefault(q, next, out _)) { staged = true; break; }
        }
        Assert.True(staged, "could not stage a setup edit on the sample ROM");

        var op = new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            Offset = 0x100,
            PreviousBytes = session.Image.RawBytes.AsSpan(0x100, 1).ToArray(),
            NewBytes = new[] { (byte)(session.Image.RawBytes[0x100] ^ 0x01) },
            Description = "test dummy binary op",
        };
        var plan = new FirmwarePatchPlan();
        plan.Operations.Add(op);
        var result = new ModRecipeResult { Success = true, Summary = "test mixed record", Plan = plan };
        var recipe = session.Recipes.First();
        int queued = session.RecordRecipeApplication(recipe, result, newSetupEdits: 1);
        Assert.Equal(1, queued);
        Assert.Equal(1, session.QueuedOperations.Count);

        bool undone = session.UndoLastSetupEdit();
        Assert.True(undone);
        Assert.Equal(0, session.QueuedOperations.Count, "mixed record's binary ops must be removed with the record");
        Assert.Equal(0, session.TotalPendingCount);
        Assert.Equal(0, session.History.Count);
        Assert.False(session.UndoLast(out _));
    }

    // F12 — remembered per-recipe parameters round-trip and clear; copies are isolated from caller mutation.
    [Fact]
    public void StudioSession_RememberedRecipeParameters_RoundTripAndClear()
    {
        if (!File.Exists(SampleRom)) return;
        var session = SampleSession();
        Assert.NotNull(session);
        var get = typeof(StudioSession).GetMethod("GetRememberedRecipeParameters", BindingFlags.Instance | BindingFlags.NonPublic)!;

        var parameters = new Dictionary<string, string> { ["Mode"] = "Apply", ["cTdp"] = "45" };
        session!.RememberRecipeParameters("uefi.test-params", parameters);
        parameters["Mode"] = "Keep"; // caller mutation must not change the remembered copy

        var remembered = get.Invoke(session, new object[] { "uefi.test-params" }) as Dictionary<string, string>;
        Assert.NotNull(remembered);
        Assert.Equal("Apply", remembered!["Mode"]);
        Assert.Equal("45", remembered["cTdp"]);

        session.RememberRecipeParameters("uefi.test-params", null);
        Assert.Null(get.Invoke(session, new object[] { "uefi.test-params" }));
    }

    // F13 — search/filter auto-selection must not append fake Back/Forward history entries.
    [Fact]
    public void SetupEditorView_BindAndSearch_DoesNotPolluteNavigationHistory()
    {
        var session = SampleSession();
        if (session?.Image.Setup == null) return;
        var s = session;
        RunSta(() =>
        {
            using var host = new Form { Width = 1200, Height = 800 };
            var view = new SetupEditorView { Dock = DockStyle.Fill };
            host.Controls.Add(view);
            host.Show();
            Application.DoEvents();
            view.Bind(s);
            Application.DoEvents();

            var histField = typeof(SetupEditorView).GetField("_history", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var idxField = typeof(SetupEditorView).GetField("_historyIdx", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var searchField = typeof(SetupEditorView).GetField("_search", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var search = (UiSearchBox)searchField.GetValue(view)!;
            int H() => ((System.Collections.ICollection)histField.GetValue(view)!).Count;
            int I() => (int)idxField.GetValue(view)!;

            Assert.Equal(0, H());
            Assert.Equal(-1, I());

            var titles = s.Image.Setup!.Forms
                .Select(f => f.Title)
                .Where(t => !string.IsNullOrWhiteSpace(t) && t.Length > 3)
                .Distinct()
                .Take(4)
                .ToList();
            foreach (var title in titles)
            {
                search.Text = title;
                Application.DoEvents();
            }
            Assert.Equal(0, H());
            Assert.Equal(-1, I());
            host.Close();
        });
    }

    // F7 — rebinding CustomizeView must not leave a disposed bitmap in the preview pane.
    [Fact]
    public void CustomizeView_Rebind_ClearsPreviewBeforeDisposingBitmaps()
    {
        var session = SampleSession();
        if (session == null || session.ImageSlots.Count == 0) return;
        var s = session;
        RunSta(() =>
        {
            using var host = new Form { Width = 1200, Height = 800 };
            var view = new CustomizeView { Dock = DockStyle.Fill };
            host.Controls.Add(view);
            host.Show();
            Application.DoEvents();
            view.Bind(s);
            Application.DoEvents();

            var recGallery = (UiCustomGallery)typeof(CustomizeView)
                .GetField("_recGallery", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            var pvOrig = (UiCustomPreviewPane)typeof(CustomizeView)
                .GetField("_recPvOrig", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
            var pvNew = (UiCustomPreviewPane)typeof(CustomizeView)
                .GetField("_recPvNew", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;

            recGallery.SelectSlot(s.ImageSlots[Math.Min(1, s.ImageSlots.Count - 1)].Index, raiseEvent: true);
            Application.DoEvents();
            var before = pvOrig.Image;
            Assert.NotNull(before);

            view.Bind(s);
            Application.DoEvents();
            Assert.True(pvOrig.Image == null || IsAlive(pvOrig.Image),
                "preview pane must be null or hold a live bitmap after rebind");
            Assert.True(IsAlive(pvNew.Image), "new preview pane must not paint a disposed bitmap");
            host.Close();
        });
    }

    private static bool IsAlive(Bitmap? bmp)
    {
        if (bmp == null) return true;
        try { return bmp.Width > 0; }
        catch { return false; }
    }

    // F10 — persisted dark preference must be applied on the first ThemeManager read (before SetColorMode).
    [Fact]
    public void ThemeManager_IsDark_LoadsPersistedPreferenceOnFirstRead()
    {
        string? oldEnv = Environment.GetEnvironmentVariable("BIOSANYTHING_UI_JSON");
        string temp = Path.Combine(Path.GetTempPath(), "biosanything_qc_theme_" + Guid.NewGuid().ToString("N") + ".json");
        var loadedField = typeof(ThemeManager).GetField("_loaded", BindingFlags.Static | BindingFlags.NonPublic)!;
        var currentField = typeof(ThemeManager).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic)!;
        try
        {
            File.WriteAllText(temp, "{\"theme\":\"dark\"}");
            Environment.SetEnvironmentVariable("BIOSANYTHING_UI_JSON", temp);
            loadedField.SetValue(null, false);
            currentField.SetValue(null, UiPalette.Light);

            Assert.True(ThemeManager.IsDark, "first IsDark read must load the persisted dark preference");
            Assert.True((bool)loadedField.GetValue(null)!, "reading Current/IsDark must mark the preference as loaded");
        }
        finally
        {
            Environment.SetEnvironmentVariable("BIOSANYTHING_UI_JSON", oldEnv);
            loadedField.SetValue(null, false);
            currentField.SetValue(null, UiPalette.Light);
            try { File.Delete(temp); } catch { }
        }
    }
}
