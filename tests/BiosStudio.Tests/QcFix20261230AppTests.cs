using System.Collections;
using System.Reflection;
using System.Runtime.ExceptionServices;
using BiosStudio.App;
using BiosStudio.App.Session;
using BiosStudio.App.Theme;
using BiosStudio.App.Views;
using BiosStudio.Codecs;
using BiosStudio.Core.Abstractions;
using BiosStudio.Engines.Legacy;
using BiosStudio.Engines.Uefi;

namespace BiosStudio.Tests;

/// <summary>
/// QC-fix regression tests (2026-12-30) for the WinForms App findings F1–F5:
/// shell Ctrl+Z stealing text-field undo, unsynchronised live session state, ToolTip retention of disposed
/// controls, busy flags left set across Bind, and the remaining unguarded file/clipboard click-handler calls.
/// </summary>
public sealed class QcFix20261230AppTests
{
    private static readonly string SampleRom = RealFixtures.P(@"c8dh-zen1\stock_C8DH_5601.CAP");

    private static readonly object BootstrapGate = new();
    private static bool _bootstrapped;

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

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target)!;

    private static void SetField(object target, string name, object value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static PatchOperation DummyOp(StudioSession session)
    {
        byte b = session.Image.RawBytes[0x100];
        return new PatchOperation
        {
            Kind = PatchOperationKind.OverwriteBytes,
            Offset = 0x100,
            PreviousBytes = new[] { b },
            NewBytes = new[] { (byte)(b ^ 0x01) },
            Description = "qc-f2 dummy op",
        };
    }

    // F1 — Ctrl+Z on the shell must leave an editable text field's native undo alone; elsewhere it still
    // triggers the shell undo.
    [Fact]
    public void MainShellForm_CtrlZ_LeavesEditableTextBoxNativeUndo()
    {
        RunSta(() =>
        {
            using var form = new MainShellForm { Width = 1100, Height = 760 };
            form.Show();
            Application.DoEvents();

            var panel = new Panel { Dock = DockStyle.Fill };
            var tb = new TextBox { Text = "typed text", Dock = DockStyle.Top };
            panel.Controls.Add(tb);
            form.Controls.Add(panel);
            panel.BringToFront();
            tb.Focus();
            Application.DoEvents();

            var onKey = typeof(MainShellForm).GetMethod("OnShellKeyDown", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var inText = new KeyEventArgs(Keys.Control | Keys.Z);
            onKey.Invoke(form, new object?[] { form, inText });
            Assert.False(inText.Handled, "Ctrl+Z with an editable TextBox focused must not be consumed by the shell");
            Assert.False(inText.SuppressKeyPress, "Ctrl+Z with an editable TextBox focused must reach the TextBox");

            // Focus elsewhere (the form itself) -> shell undo shortcut still consumes Ctrl+Z.
            form.ActiveControl = null;
            tb.Parent = null;
            tb.Dispose();
            panel.Dispose();
            Application.DoEvents();

            var elsewhere = new KeyEventArgs(Keys.Control | Keys.Z);
            onKey.Invoke(form, new object?[] { form, elsewhere });
            Assert.True(elsewhere.Handled, "Ctrl+Z outside a text field must still trigger the shell undo");
            form.Close();
        });
    }

    // F2 — Component 1: CompileEffectivePlan must never enumerate the live queued-op/history lists while the
    // UI thread is queueing, and must not throw "Collection was modified".
    [Fact]
    public void StudioSession_CompileEffectivePlan_ConcurrentQueueOperation_NoRace()
    {
        if (!File.Exists(SampleRom)) return;
        EnsureBootstrapped();
        var session = StudioSession.LoadFromFile(SampleRom);

        int compileLoops = 0, compileErrors = 0;
        string firstError = "";
        int stop = 0;
        Exception? threadErr = null;
        var worker = new Thread(() =>
        {
            try
            {
                while (Volatile.Read(ref stop) == 0)
                {
                    try
                    {
                        var plan = session.CompileEffectivePlan(false, false);
                        Assert.NotNull(plan);
                        compileLoops++;
                    }
                    catch (Exception ex)
                    {
                        compileErrors++;
                        if (firstError.Length == 0) firstError = ex.GetType().Name + ": " + ex.Message;
                    }
                }
            }
            catch (Exception ex) { threadErr = ex; }
        });
        worker.IsBackground = true;
        worker.Start();

        for (int i = 0; i < 400; i++)
            session.QueueOperation(DummyOp(session), "Test", "queued " + i);

        Volatile.Write(ref stop, 1);
        Assert.True(worker.Join(TimeSpan.FromSeconds(30)), "compile worker did not stop");
        if (threadErr != null) ExceptionDispatchInfo.Capture(threadErr).Throw();

        Assert.True(compileLoops > 0, "worker never compiled a plan");
        Assert.Equal(0, compileErrors, "concurrent CompileEffectivePlan errors: " + firstError);
        Assert.Equal(400, session.QueuedOperations.Count);
    }

    // F2 — Component 2: the session gate serialises RunExclusive (recipe Preview/BuildPlan, Setup edits) with
    // QueueOperation / Undo / dry-build compile.
    [Fact]
    public void StudioSession_RunExclusive_BlocksQueueOperationUntilReleased()
    {
        if (!File.Exists(SampleRom)) return;
        EnsureBootstrapped();
        var session = StudioSession.LoadFromFile(SampleRom);

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var holder = new Thread(() =>
        {
            session.RunExclusive(() =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
            });
        });
        holder.IsBackground = true;
        holder.Start();
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "RunExclusive holder did not enter");

        var queued = Task.Run(() => session.QueueOperation(DummyOp(session), "Test", "waits for gate"));
        Assert.False(queued.Wait(200), "QueueOperation must block while the session gate is held");
        // QueuedOperations / HasPendingChanges take the same gate, so they cannot be read while the holder owns it:
        // a read here blocks until the holder's timeout and then races the queued task for the lock (flaky count).
        Assert.False(queued.IsCompleted, "queued operation must still be blocked before the gate is released");

        release.Set();
        Assert.True(queued.Wait(TimeSpan.FromSeconds(10)), "QueueOperation must complete once the gate is released");
        Assert.True(holder.Join(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, session.QueuedOperations.Count);
    }

    // F3 — disposing a control that had a UiTip tooltip must detach it from the per-form ToolTip so the tooltip
    // does not retain every short-lived recipe row / dashboard chip until the form closes.
    [Fact]
    public void UiTip_DisposedControls_AreRemovedFromPerFormToolTip()
    {
        RunSta(() =>
        {
            using var form = new Form { Width = 400, Height = 300 };
            var panel = new Panel { Dock = DockStyle.Fill };
            form.Controls.Add(panel);
            form.CreateControl();
            _ = form.Handle;

            int ToolCount()
            {
                var byForm = typeof(UiTip).GetField("ByForm", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null) as IDictionary;
                Assert.NotNull(byForm);
                foreach (DictionaryEntry e in byForm!)
                {
                    if (!ReferenceEquals(e.Key, form)) continue;
                    var tip = e.Value!;
                    var toolsField = tip.GetType().GetField("_tools", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (toolsField != null && toolsField.GetValue(tip) is ICollection col) return col.Count;
                    foreach (var f in tip.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
                        if (f.GetValue(tip) is IDictionary d) return d.Count;
                }
                return -1;
            }

            for (int round = 0; round < 3; round++)
            {
                for (int i = 0; i < 20; i++)
                {
                    var lbl = new Label { Text = "row " + i };
                    panel.Controls.Add(lbl);
                    UiTip.Set(lbl, "tooltip " + i);
                }
                Assert.Equal(20, ToolCount(), $"round {round}: live tooltip entries before dispose");

                var old = panel.Controls.Cast<Control>().ToList();
                panel.Controls.Clear();
                foreach (var c in old) c.Dispose();

                Assert.Equal(0, ToolCount(), $"round {round}: disposed controls must be detached from the form ToolTip");
            }
        });
    }

    // F4 — Bind must reset the busy flags (and re-enable the affected action buttons) so a stale background task
    // from the previous ROM cannot leave the new session's actions disabled.
    [Fact]
    public void RecipesView_Bind_ResetsBusyFlagsAndButtons()
    {
        RunSta(() =>
        {
            using var host = new Form { Width = 1200, Height = 800 };
            var view = new RecipesView { Dock = DockStyle.Fill };
            host.Controls.Add(view);
            host.Show();
            Application.DoEvents();

            SetField(view, "_recipeBusy", true);
            SetField(view, "_patchBusy", true);
            Field<Button>(view, "_bPatchPreview").Enabled = false;
            Field<Button>(view, "_bPatchApply").Enabled = true;
            Field<Button>(view, "_bScanTables").Enabled = false;
            Field<Button>(view, "_bDiffRom").Enabled = false;

            view.Bind(null);
            Application.DoEvents();

            Assert.False(Field<bool>(view, "_recipeBusy"), "_recipeBusy must be reset by Bind");
            Assert.False(Field<bool>(view, "_patchBusy"), "_patchBusy must be reset by Bind");
            Assert.True(Field<Button>(view, "_bPatchPreview").Enabled, "patch preview button must be usable on the new session");
            Assert.False(Field<Button>(view, "_bPatchApply").Enabled);
            Assert.True(Field<Button>(view, "_bScanTables").Enabled);
            Assert.False(Field<Button>(view, "_bDiffRom").Enabled);
            host.Close();
        });
    }

    [Fact]
    public void HardwareTablesView_Bind_ResetsMicrocodeBusyState()
    {
        RunSta(() =>
        {
            using var host = new Form { Width = 1200, Height = 800 };
            var view = new HardwareTablesView { Dock = DockStyle.Fill };
            host.Controls.Add(view);
            host.Show();
            Application.DoEvents();

            SetField(view, "_ucodeBusy", true);
            Field<UiButton>(view, "_bDonorBrowse").Enabled = false;
            Field<UiButton>(view, "_bUcodeApply").Enabled = true;

            view.Bind(null);
            Application.DoEvents();

            Assert.False(Field<bool>(view, "_ucodeBusy"), "_ucodeBusy must be reset by Bind");
            Assert.True(Field<UiButton>(view, "_bDonorBrowse").Enabled, "donor browse button must be usable on the new session");
            Assert.False(Field<UiButton>(view, "_bUcodeApply").Enabled);
            host.Close();
        });
    }

    [Fact]
    public void CustomizeView_Bind_ResetsBusyFlagsAndButtons()
    {
        RunSta(() =>
        {
            using var host = new Form { Width = 1200, Height = 800 };
            var view = new CustomizeView { Dock = DockStyle.Fill };
            host.Controls.Add(view);
            host.Show();
            Application.DoEvents();

            SetField(view, "_imgBusy", true);
            SetField(view, "_recBusy", true);
            SetField(view, "_themeBusy", true);
            Field<UiButton>(view, "_bImgApply").Enabled = false;
            Field<UiButton>(view, "_bRecApply").Enabled = false;
            Field<UiButton>(view, "_bThemeApply").Enabled = false;

            view.Bind(null);
            Application.DoEvents();

            Assert.False(Field<bool>(view, "_imgBusy"), "_imgBusy must be reset by Bind");
            Assert.False(Field<bool>(view, "_recBusy"), "_recBusy must be reset by Bind");
            Assert.False(Field<bool>(view, "_themeBusy"), "_themeBusy must be reset by Bind");
            Assert.True(Field<UiButton>(view, "_bImgApply").Enabled);
            Assert.True(Field<UiButton>(view, "_bRecApply").Enabled);
            Assert.True(Field<UiButton>(view, "_bThemeApply").Enabled);
            host.Close();
        });
    }

    // F5 — the shared safe file/clipboard wrapper reports failures via status + error sink and returns false
    // instead of letting the exception escape the click handler.
    [Fact]
    public void UiSafe_TryRun_ReportsFailureWithoutThrowing()
    {
        RunSta(() =>
        {
            var asm = typeof(UiTip).Assembly;
            var t = asm.GetType("BiosStudio.App.Theme.UiSafe");
            Assert.NotNull(t, "UiSafe helper type must exist");
            var sinkProp = t!.GetProperty("ErrorSink", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            var tryRun = t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Single(m => m.Name == "TryRun" && !m.IsGenericMethodDefinition && m.GetParameters().Length == 6);

            var statuses = new List<string>();
            var errors = new List<(string Title, string Body)>();
            Action<string> status = s => statuses.Add(s);
            Action<Control, string, string> sink = (_, title, body) => errors.Add((title, body));
            object? oldSink = sinkProp.GetValue(null);
            using var owner = new Control();
            try
            {
                sinkProp.SetValue(null, sink);

                // Throwing action: swallowed, reported, returns false.
                var args = new object?[]
                {
                    owner, status, "prefix: ", "Test Title", "Lead text:", new Action(() => throw new IOException("disk full")),
                };
                bool ok = (bool)tryRun.Invoke(null, args)!;
                Assert.False(ok, "TryRun must return false when the action throws");
                Assert.Equal(1, statuses.Count);
                Assert.Contains("prefix: disk full", statuses[0]);
                Assert.Equal(1, errors.Count);
                Assert.Equal("Test Title", errors[0].Title);
                Assert.Contains("Lead text:", errors[0].Body);
                Assert.Contains("disk full", errors[0].Body);

                // Success path: no error, returns true.
                bool ran = false;
                var okArgs = new object?[]
                {
                    owner, status, "prefix: ", "Test Title", "Lead text:", new Action(() => ran = true),
                };
                Assert.True((bool)tryRun.Invoke(null, okArgs)!);
                Assert.True(ran);
                Assert.Equal(1, errors.Count);
            }
            finally
            {
                sinkProp.SetValue(null, oldSink);
            }
        });
    }
}
