using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PlaxisProMax.Chat;
using PlaxisProMax.Licensing;
using PlaxisProMax.Mcp;
using PlaxisProMax.Plaxis;
using PlaxisProMax.UI;

namespace PlaxisProMax;

/// <summary>
/// "PlaxisProMax.exe --screenshots folder": the windows with sample content, drawn to PNG files, so the user sees how they
/// look without Plaxis or Claude (the Windows build on GitHub runs it and keeps the pictures). Nothing connects or starts.
/// </summary>
internal static class Screenshots
{
    public static int Run(string folder)
    {
        Directory.CreateDirectory(folder);
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        LicenseState.Override = () => new LicenseState.Status(LicenseState.Kind.Locked, "SPM-7K2Q-9XW4-M3TD", null, LicenseKey.Check.Invalid, null);
        using var link = new PlaxisLink(() => throw new InvalidOperationException("Screenshots don't start Plaxis."));

        var chat = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        app.MainWindow = chat;
        Shoot(chat, Path.Combine(folder, "1-chat.png"), w => ((ChatWindow)w).ShowSample());
        var approval = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(approval, Path.Combine(folder, "2-approval.png"), w => ((ChatWindow)w).ShowSampleApproval());
        var connect = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(connect, Path.Combine(folder, "3-connect.png"), w => ((ChatWindow)w).ShowSampleConnect());
        Shoot(new SettingsWindow(null), Path.Combine(folder, "4-settings.png"));
        LicenseWindow.Open();
        Shoot(app.Windows.OfType<Window>().Last(w => w.GetType().Name == "LicenseWindow"), Path.Combine(folder, "5-license.png"), shown: true);
        Shoot(new PhoneConnectWindow(sample: true), Path.Combine(folder, "6-phone.png"));
        var bug = new ReportBugWindow();
        Shoot(bug, Path.Combine(folder, "7-report-bug.png"), w => ((ReportBugWindow)w).Fill("The boreholes came out 2 m too low after create_boreholes; the log says the top is at +3.5."));
        var update = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(update, Path.Combine(folder, "8-update-ready.png"), w => { ((ChatWindow)w).ShowSample(); ((ChatWindow)w).ShowSampleUpdate("0.2.0"); });
        var crew = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(crew, Path.Combine(folder, "9-crew.png"), w => ((ChatWindow)w).ShowSampleCrew());
        var job = new JobWindow(2);
        Shoot(job, Path.Combine(folder, "10-job.png"), w => ((JobWindow)w).ShowSample());
        Shoot(new SettingsWindow(null), Path.Combine(folder, "11-settings-crew.png"), w => ((SettingsWindow)w).ScrollTo("Crew"));
        var auto = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(auto, Path.Combine(folder, "12-autopilot.png"), w => ((ChatWindow)w).ShowSampleAutopilot());
        More(link, folder);
        var files = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(files, Path.Combine(folder, "18-files.png"), w => ((ChatWindow)w).ShowSampleFiles(Path.Combine(Path.GetTempPath(), "ppm-made-" + Guid.NewGuid().ToString("N"))));
        var shrunk = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(shrunk, Path.Combine(folder, "19-shrink.png"), w => ((ChatWindow)w).ShowSampleShrunk());
        var questions = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(questions, Path.Combine(folder, "20-questions.png"), w => ((ChatWindow)w).ShowSampleQuestions());
        var handoff = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(handoff, Path.Combine(folder, "21-over-to-you.png"), w => ((ChatWindow)w).ShowSampleHandoff());
        var home = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(home, Path.Combine(folder, "17-home.png"), w => ((ChatWindow)w).ShowSampleHome());
        var wide = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(wide, Path.Combine(folder, "25-large.png"), w => ((ChatWindow)w).ShowSampleWide());
        var briefed = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(briefed, Path.Combine(folder, "24-brief.png"), w => ((ChatWindow)w).ShowSampleBrief());
        var explore = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(explore, Path.Combine(folder, "22-explore.png"), w => ((ChatWindow)w).ShowSampleHome("explore"));
        var tailored = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(tailored, Path.Combine(folder, "23-tailored.png"), w => ((ChatWindow)w).ShowSampleHome("tailored"));
        var changed = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(changed, Path.Combine(folder, "27-what-changed.png"), w => ((ChatWindow)w).ShowSampleChanges(Path.Combine(Path.GetTempPath(), "ppm-made-" + Guid.NewGuid().ToString("N"))));
        var bigPdf = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(bigPdf, Path.Combine(folder, "28-large-pdf-and-dwg.png"), w => ((ChatWindow)w).ShowSampleLargeFiles());
        var second = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true, beside: chat);
        Shoot(second, Path.Combine(folder, "29-undo-all.png"), w => { ((ChatWindow)w).ShowSample(); ((ChatWindow)w).ShowSampleUndoAll(); });
        app.Shutdown();
        return 0;
    }

    /// <summary>The Menu's parts, with a few sample chats, notes and routines kept in a folder of their own.</summary>
    private static void More(PlaxisLink link, string folder)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ppm-shots-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        ChatStore.RootOverride = Path.Combine(temp, "chats");
        MemoryNotes.FileOverride = Path.Combine(temp, "memory.md");
        Crew.FolderOverride = temp;
        var now = DateTime.UtcNow;
        void Chat(string name, string type, TimeSpan ago, bool pinned, string key = ChatScope.Unsaved, string title = "Quay wall")
        {
            var conv = ChatStore.New(key, title, type);
            conv.Name = name;
            conv.Pinned = pinned;
            conv.Items.Add(new ChatItem { Kind = "user", Text = name, Time = now - ago });
            conv.Items.Add(new ChatItem { Kind = "assistant", Text = "Done.", Time = now - ago });
            ChatStore.Save(conv);
            // The history sorts by when a chat was last used.
            if (conv.File.Length > 0 && File.Exists(conv.File)) { conv.Updated = now - ago; ChatStore.Save(conv, touch: false); }
        }
        Chat("Model from the borehole logs", ChatTypes.Coordinator, TimeSpan.FromHours(2), pinned: true);
        Chat("Six phases and the anchor forces", ChatTypes.Coordinator, TimeSpan.FromDays(1), pinned: false);
        Chat("Why did phase 4 fail?", ChatTypes.Simple, TimeSpan.FromDays(3), pinned: false);
        Chat("Results per phase to Excel", ChatTypes.Simple, TimeSpan.FromDays(12), pinned: false);
        Chat("Mesh finer around the wall", ChatTypes.Simple, TimeSpan.FromDays(45), pinned: false);
        var history = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(history, Path.Combine(folder, "13-history.png"), w => ((ChatWindow)w).ShowSampleHistory());
        var prompts = new ChatWindow(link, new PlaxisInstall.StartArgs(null, null, null, false), () => null!, sample: true);
        Shoot(prompts, Path.Combine(folder, "14-saved-prompts.png"), w => ((ChatWindow)w).ShowSamplePrompts());

        ChatScope.Set(@"plaxis:c:\jobs\quay wall.p2dx", "Quay wall", "");
        MemoryNotes.Change(sections =>
        {
            MemoryNotes.Add(sections, null, "Reports in kN and m, levels in m CD");
            MemoryNotes.Add(sections, null, "HS small for sands and stiff clays unless I say otherwise");
            MemoryNotes.Add(sections, ChatScope.NotesKey, "The wall toe is at -14 m CD");
            MemoryNotes.Add(sections, ChatScope.NotesKey, "Design water level +1.2, low water -0.8");
            return true;
        });
        Shoot(ChatWindow.NotesWindow(null), Path.Combine(folder, "15-notes.png"));
        Shoot(new UserFoldersWindow(), Path.Combine(folder, "26-folders.png"));

        var nightly = new Routine { Id = "r1", Name = Routines.Presets[0].Name, Task = Routines.Presets[0].Task, Time = Routines.Presets[0].Time, Created = now.AddDays(-9) };
        nightly.Runs.Add(new RoutineRun { Started = now.AddHours(-7), Due = DateTime.Today.AddHours(1), State = JobBoard.Done, Ended = now.AddHours(-6.6), Job = 4, ChatTitle = "Routine · Nightly calculation", Model = "Quay wall",
            Summary = "All six phases calculated. Phase 5 needed 38 steps; none failed." });
        var excel = new Routine { Id = "r2", Name = Routines.Presets[1].Name, Task = Routines.Presets[1].Task, Time = Routines.Presets[1].Time, Model = "Quay wall", Created = now.AddDays(-3) };
        Routines.Save(temp, [nightly, excel]);
        Shoot(new RoutinesWindow(temp, "Quay wall"), Path.Combine(folder, "16-routines.png"));
        try { Directory.Delete(temp, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void Shoot(Window window, string file, Action<Window>? fill = null, bool shown = false)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -20000;
        window.Top = 0;
        window.ShowActivated = false;
        window.ShowInTaskbar = false;
        if (!shown) window.Show();
        fill?.Invoke(window);
        Pump(TimeSpan.FromSeconds(1.5));
        if (window.Content is FrameworkElement content)
        {
            var scale = 2.0;
            var w = Math.Max(1, (int)Math.Ceiling(content.ActualWidth * scale));
            var h = Math.Max(1, (int)Math.Ceiling(content.ActualHeight * scale));
            var bitmap = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
            // The window's background under the content (the content itself may be transparent).
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(window.Background ?? Brushes.White, null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
                dc.DrawRectangle(new VisualBrush(content), null, new Rect(0, 0, content.ActualWidth, content.ActualHeight));
            }
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(file);
            encoder.Save(stream);
            Console.WriteLine($"Saved {file} ({w}x{h})");
        }
        window.Close();
    }

    private static void Pump(TimeSpan time)
    {
        var until = DateTime.UtcNow + time;
        while (DateTime.UtcNow < until)
        {
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, () => frame.Continue = false);
            Dispatcher.PushFrame(frame);
            Thread.Sleep(30);
        }
    }
}

internal sealed partial class ChatWindow
{
    /// <summary>A sample chat: a borehole log turned into a model, with the steps and the answer.</summary>
    internal void ShowSample()
    {
        _plaxisState.Text = "PLAXIS 2D 2024.2 · Harbour wall";
        _conversation.Name = "Harbour wall";
        ShowTitle();
        ShowItem(new ChatItem { Kind = "user", Text = "Build the soil from BH-03 in the attached log, then add the excavation phases to -6 m in 2 m steps." });
        ShowItem(new ChatItem { Kind = "tool", Name = "status", Text = "Checked the open Plaxis project", State = "done" });
        ShowItem(new ChatItem { Kind = "tool", Name = "find_kept_code", Text = "Looked for kept code: boreholes from a log", State = "done" });
        ShowItem(new ChatItem { Kind = "tool", Name = "create_soil_material", Text = "Made 3 soil materials", State = "done" });
        ShowItem(new ChatItem { Kind = "tool", Name = "create_boreholes", Text = "Made borehole BH-03 with 3 layers", State = "done" });
        ShowItem(new ChatItem { Kind = "tool", Name = "add_phase", Text = "Added 3 phases", State = "done" });
        ShowItem(new ChatItem { Kind = "assistant", Text =
            "Done. BH-03 is in the model with three layers, and the excavation is staged in three phases.\n\n" +
            "| Layer | From | To | Material |\n|---|---|---|---|\n| Made ground | 0.0 | -1.8 m | Fill (HS small) |\n| Soft clay | -1.8 | -7.5 m | Clay (SS) |\n| Dense sand | -7.5 | -20.0 m | Sand (HS) |\n\n" +
            "The phases are **Excavate to -2 m**, **-4 m** and **-6 m**, each after the one before. Nothing is calculated yet. " +
            "Say *calculate* when you want them run." });
        _input.Text = "Calculate the three phases and send me the wall's bending moments in Excel";
    }

    /// <summary>A new chat, before anything is asked: the greeting and the ideas.</summary>
    internal void ShowSampleHome(string tab = "home")
    {
        _plaxisState.Text = "PLAXIS 2D 2024.2 · Harbour wall";
        ShowTitle();
        _home.ShowSample("Hey Ahmed!", tab);
    }

    /// <summary>Files in and out: a report and a drawing attached, a Word report and an Excel workbook made, shown as cards.</summary>
    internal void ShowSampleFiles(string folder)
    {
        _plaxisState.Text = "PLAXIS 2D 2024.2 · Harbour wall";
        _conversation.Name = "Report for the wall";
        ShowTitle();
        ShowItem(new ChatItem { Kind = "user", Text = "Write the calculation report in Word and the results per phase in Excel. The design basis and the section drawing are attached." });
        ShowItem(new ChatItem { Kind = "tool", Name = "read_drawing_file", Text = "Read a drawing: Section A.dxf", State = "done" });
        ShowItem(new ChatItem { Kind = "tool", Name = "results_to_excel", Text = "Results to Excel: 6 phases", State = "done" });
        ShowItem(new ChatItem { Kind = "tool", Name = "make_document", Text = "Make a Word document: Harbour wall calculation report", State = "done" });
        Directory.CreateDirectory(folder);
        var word = Path.Combine(folder, "Harbour wall calculation report.docx");
        var excel = Path.Combine(folder, "Harbour wall results.xlsx");
        File.WriteAllBytes(word, new byte[48 * 1024]);
        File.WriteAllBytes(excel, new byte[23 * 1024]);
        ShowItem(new ChatItem { Kind = "file", Name = "make_document", Files = [word, excel] });
        ShowItem(new ChatItem { Kind = "assistant", Text = "Both files are ready. The report has the design basis, the soil parameters, the six phases and the wall's moments and deflections; the workbook has one sheet per phase and a summary." });
        _attached.Add(@"C:\Jobs\Harbour wall\Design basis rev B.pdf");
        _attached.Add(@"C:\Jobs\Harbour wall\Section A.dxf");
        ShowChips();
    }

    /// <summary>What changed since a snapshot: the table in the chat and the CSV with every change.</summary>
    internal void ShowSampleChanges(string folder)
    {
        _plaxisState.Text = "PLAXIS 2D 2024.2 · Harbour wall";
        _conversation.Name = "What changed since issue A";
        ShowTitle();
        ShowItem(new ChatItem { Kind = "user", Text = "What changed in the model since issue A?" });
        ShowItem(new ChatItem { Kind = "tool", Name = "model_snapshot", Text = "Snapshot of the project: compare issue A with now", State = "done" });
        Directory.CreateDirectory(folder);
        var csv = Path.Combine(folder, "Changes Harbour wall 2026-11-25 0910.csv");
        File.WriteAllBytes(csv, new byte[6 * 1024]);
        ShowItem(new ChatItem { Kind = "file", Name = "model_snapshot", Files = [csv] });
        ShowItem(new ChatItem { Kind = "assistant", Text = "Since **issue A** (20 November) 1 object was added and 5 properties changed.\n\n" +
            "| What | Change | Before | After |\n|---|---|---|---|\n" +
            "| Soft clay | cref | 5 kPa | 8 kPa |\n" +
            "| Soft clay | E50ref | 4000 | 5500 |\n" +
            "| Wall | Material | AZ 26 | AZ 36 |\n" +
            "| Anchor row 2 | Level | -3.5 m | -4.0 m |\n" +
            "| Excavate to -6 | Water level | -5.5 m | -6.5 m |\n" +
            "| Surcharge 2 | added | | 20 kN/m² |\n\n" +
            "The wall section and the anchor level change the design; the file has every change." });
    }

    /// <summary>A report too large to send whole, split into parts by itself, and a DWG read directly.</summary>
    internal void ShowSampleLargeFiles()
    {
        _plaxisState.Text = "PLAXIS 2D 2024.2 · Harbour wall";
        _conversation.Name = "Ground report and section";
        ShowTitle();
        ShowItem(new ChatItem { Kind = "user", Text = "Take the design parameters of the soft clay from the ground report and the wall levels from the section drawing." });
        ShowItem(new ChatItem { Kind = "tool", Name = "Grep", Text = "Search: Ground investigation report - text.txt", State = "done" });
        ShowItem(new ChatItem { Kind = "tool", Name = "read_pdf_part", Text = "Ground investigation report - part 3 (pages 201-300).pdf", State = "done" });
        ShowItem(new ChatItem { Kind = "tool", Name = "read_pdf_part", Text = "Ground investigation report - part 5 (pages 401-460).pdf", State = "done" });
        ShowItem(new ChatItem { Kind = "tool", Name = "read_drawing_file", Text = "Read a drawing: Section A.dwg", State = "done" });
        ShowItem(new ChatItem { Kind = "assistant", Text = "The report has 460 pages and 64 MB, so I read it in 5 parts; the parameters are in parts 3 and 5.\n\n" +
            "| Soft clay | Value | Page |\n|---|---|---|\n" +
            "| Unit weight | 16.5 kN/m³ | 214 |\n" +
            "| cu | 25 kPa at -2 m, +1.8 kPa/m | 231 |\n" +
            "| Cc / Cs | 0.42 / 0.06 | 408 |\n" +
            "| OCR | 1.3 | 412 |\n\n" +
            "From **Section A.dwg** (layer WALL, drawn in mm): top of wall +2.50, toe -14.00, anchor rows at -1.50 and -3.50." });
        _attached.Add(@"C:\Jobs\Harbour wall\Ground investigation report.pdf");
        _attached.Add(@"C:\Jobs\Harbour wall\Section A.dwg");
        ShowChips();
    }

    /// <summary>A sample approval card: new code, shown before it runs.</summary>
    internal void ShowSampleApproval()
    {
        _plaxisState.Text = "PLAXIS 3D 2024.2 · Quay deck";
        ShowItem(new ChatItem { Kind = "user", Text = "Export the anchor forces for every phase to Excel." });
        ShowItem(new ChatItem { Kind = "tool", Name = "find_kept_code", Text = "Looked for kept code: anchor forces", State = "done" });
        _ = AskAsync(new ApprovalRequest(Tools.RunPlaxisCodeTool.ToolName, "Run new Plaxis code", "No kept code reads anchor forces yet, so this is new code. Read it before allowing.",
            "for phase in g_o.Phases:\n    forces = g_o.getresults(g_o.NodeToNodeAnchor_1, phase, g_o.ResultTypes.NodeToNodeAnchor.AnchorForce2D, 'node')\n    rows.append((label(phase), max(forces, key=abs)))\nresult = rows",
            true), CancellationToken.None);
    }

    /// <summary>The card shown when the window was started outside Plaxis and has no password.</summary>
    internal void ShowSampleConnect()
    {
        _plaxisState.Text = "Not connected to Plaxis";
        ShowConnectCard(10000, "");
    }
}
