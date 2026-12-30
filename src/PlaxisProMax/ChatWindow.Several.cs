using System.Windows;
using System.Windows.Controls;
using PlaxisProMax.Chat;
using PlaxisProMax.Tools;
using PlaxisProMax.UI;

namespace PlaxisProMax;

/// <summary>
/// Several chats at once, and Undo all. Another chat has a window of its own beside the main one, on the same Plaxis and
/// the same tools; it is a Simple chat (the coordinator, autopilot, routines, phone and Away stay with the main window).
/// All chats read at the same time and one at a time changes the project (Tools.ChangeTurns). After an answer that
/// changed something, a line under it offers to take the whole of it back (Tools.UndoAll).
/// </summary>
internal sealed partial class ChatWindow
{
    /// <summary>Every chat window that is open, the main one first.</summary>
    private static readonly List<ChatWindow> Open = [];

    private const string ExtraNote = "This chat works at the same time as the others. They all read at once; one at a time changes the project, and a change asked for meanwhile waits until that chat has finished.";

    private Border? _undoAll;
    private bool _undone, _undoing;

    /// <summary>The key this chat's calls come with (JobBoard.ChatKey).</summary>
    private string ChatKey => JobBoard.ChatKey(_conversation.Id);

    /// <summary>The chat whose answer is counted as running, so the turn is given back even when another chat was shown meanwhile.</summary>
    private string _heldFor = "";

    private void HoldTurn(bool busy)
    {
        if (_heldFor.Length > 0) _mcp().Busy(_heldFor, false);
        _heldFor = busy ? ChatKey : "";
        if (busy) _mcp().Busy(_heldFor, true);
    }

    private void OpenedWindow(ChatWindow? beside)
    {
        Open.Add(this);
        Closed += (_, _) => Open.Remove(this);
        if (beside is not null)
        {
            // To the left of the window it came from, or a step down where the screen ends.
            var area = SystemParameters.WorkArea;
            Height = Math.Min(Height, area.Height - 16);
            var left = beside.WindowState == WindowState.Normal ? beside.Left - Width - 8 : area.Left + 40;
            Left = left >= area.Left ? left : Math.Min(beside.Left + 36, area.Right - Width);
            Top = left >= area.Left ? Math.Max(area.Top, beside.Top) : Math.Min(beside.Top + 36, Math.Max(area.Top, area.Bottom - Height));
            Closing += (_, _) =>
            {
                Save();
                HoldTurn(false);
            };
        }
        // The main window ends the program: the others are closed first, each saving its chat.
        else Closing += (_, e) =>
        {
            if (e.Cancel) return;
            foreach (var w in Open.Where(w => w._extra).ToList()) w.Close();
        };
    }

    /// <summary>The window that shows this saved chat, or null.</summary>
    private static ChatWindow? WindowOf(string file, string id = "") =>
        Open.FirstOrDefault(w => file.Length > 0 && string.Equals(w._conversation.File, file, StringComparison.OrdinalIgnoreCase) || id.Length > 0 && w._conversation.Id == id);

    /// <summary>The window of the chat that asks for an approval; null for one that has closed.</summary>
    internal static ChatWindow? WithKey(string chatKey) => Open.FirstOrDefault(w => w.ChatKey == chatKey);

    private void ToFront()
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        _input.Focus();
    }

    private void OpenAnother()
    {
        if (Open.Count >= ChangeTurns.MaxChats)
        {
            Note($"{ChangeTurns.MaxChats} chats are open already. Close one of them first.");
            return;
        }
        new ChatWindow(_link, _start, _mcp, beside: this).Show();
    }

    private async Task StartExtraAsync(ChatWindow beside)
    {
        _conversation = ChatStore.New(beside._conversation.Key, beside._conversation.Title, ChatTypes.Simple);
        AttachCrew();
        ShowPlaxis(_link.Connected);
        Note(ExtraNote);
        _input.Focus();
        _claude = beside._claude;
        if (_claude is null) await FindClaudeAsync();
    }

    /// <summary>A new request from the user: its approvals and its Undo all start here.</summary>
    private void NewTask(string asked) => _mcp().NewTask(ChatKey, _conversation.Name.Trim(), JobBoard.OneLine(asked, 80));

    // ---- Undo all ----------------------------------------------------------------------------------------------------

    /// <summary>Under an answer that changed something: what changed, and Undo all. Not kept with the chat: Plaxis's undo isn't either.</summary>
    private void ShowUndoAll()
    {
        HideUndoAll();
        // A coordinator's jobs may still be changing things.
        if (_sample || _busy || _undoing || _crew is { JobsOpen: true } || _mcp().CanUndoAll(ChatKey) is not { } job) return;
        PutUndoAll(job.PlaxisChanges, job.ModelChanges, job.Asked);
    }

    private void PutUndoAll(int inPlaxis, int inModeller, string asked)
    {
        static string Times(int n, string where) => $"{n} change{(n == 1 ? "" : "s")} in {where}";
        var what = string.Join(" and ", new[] { inPlaxis > 0 ? Times(inPlaxis, "Plaxis") : "", inModeller > 0 ? Times(inModeller, "the Modeller") : "" }.Where(t => t.Length > 0));
        var undo = Brand.Button("Undo all");
        undo.ToolTip = "Takes back everything this request changed, with Plaxis's own undo, and checks that the project holds what it held before. Files that were written stay.";
        System.Windows.Automation.AutomationProperties.SetHelpText(undo, (string)undo.ToolTip);
        undo.Click += async (_, _) => await UndoAllNow(what, asked);
        var row = new DockPanel { Margin = new Thickness(0, ChatUi.S2, 0, 0) };
        DockPanel.SetDock(undo, Dock.Right);
        row.Children.Add(undo);
        var text = Wrapped(ChatUi.Small("This request made " + what + "."));
        text.VerticalAlignment = VerticalAlignment.Center;
        text.Margin = new Thickness(0, 0, ChatUi.S3, 0);
        row.Children.Add(text);
        _undoAll = new Border { Child = row };
        _messages.Children.Add(_undoAll);
        ScrollToEnd();
    }

    private void HideUndoAll()
    {
        if (_undoAll is null) return;
        _messages.Children.Remove(_undoAll);
        _undoAll = null;
    }

    private async Task UndoAllNow(string what, string asked)
    {
        if (_busy || _undoing) return;
        var sure = MessageBox.Show(this, $"Take back {what}{(asked.Length > 0 ? $" made for \"{asked}\"" : "")}?\n\nWhat you changed by hand in Plaxis since then is taken back too, because Plaxis undoes in order. The project file on disk is not touched until you save.",
            "Undo all", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (sure != MessageBoxResult.OK || _busy) return;
        _undoing = true;
        HideUndoAll();
        SetBusy(true);
        _working.Text = "Undoing…";
        try
        {
            var result = await _mcp().UndoAllAsync(ChatKey, CancellationToken.None);
            if (result.IsError) Error(result.Text);
            else Note(result.Text);
            _undone = true;
            Save();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or OperationCanceledException) { Error("Undo all stopped: " + ex.Message); }
        finally
        {
            _undoing = false;
            SetBusy(false);
        }
        ShowUndoAll();
        SendTypedMeanwhile();
    }

    /// <summary>With the next message the chat hears that its last work was taken back, so it doesn't build on it.</summary>
    private string TakeUndone()
    {
        if (!_undone) return "";
        _undone = false;
        return "\n\n[Plaxis ProMax, not typed by the user: the user pressed Undo all, so the changes of the request before this were taken back. Look at the project before you build on them.]";
    }

    /// <summary>For the screenshots: the line under an answer that changed the project.</summary>
    internal void ShowSampleUndoAll() => PutUndoAll(6, 0, "Add a second row of anchors");
}
