using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using FlaUI.Core;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using FlaUI.UIA3;

namespace NoteManager.Desktop.UiTests.Infrastructure;

internal sealed class NoteManagerAppSession : IDisposable
{
    private const string PluginsDialogTitle = "Plugins";

    private readonly UIA3Automation _automation;
    private readonly Application _application;
    private readonly string? _automationPipeName;
    private bool _disposed;

    private NoteManagerAppSession(
        Application application,
        UIA3Automation automation,
        Window mainWindow,
        string? automationPipeName)
    {
        _application = application;
        _automation = automation;
        MainWindow = mainWindow;
        _automationPipeName = automationPipeName;
    }

    public Window MainWindow { get; }

    public void TerminateWithoutSaving()
    {
        _application.Kill();
        WaitForExit();
    }

    public void WaitForExit()
        => UiWait.Until(() => _application.HasExited, "the launched NoteManager process to exit");

    public static NoteManagerAppSession Launch(
        string folderPath, bool enableAutomation = false, Uri? infostackerBaseUri = null,
        string? executablePath = null, Uri? httpsProxy = null)
    {
        var executable = executablePath ?? UiTestPaths.ApplicationExecutable;
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(executable)
        };
        startInfo.ArgumentList.Add("--folder");
        startInfo.ArgumentList.Add(folderPath);
        if (infostackerBaseUri is not null)
        {
            if (!infostackerBaseUri.IsLoopback)
            {
                throw new ArgumentException("UI tests may only publish to a local service.");
            }
            startInfo.ArgumentList.Add("--infostacker-base-url");
            startInfo.ArgumentList.Add(infostackerBaseUri.AbsoluteUri);
            // Keep the test local even if a regression makes the plugin use its HTTPS default.
            httpsProxy ??= infostackerBaseUri;
        }
        if (httpsProxy is not null)
        {
            startInfo.Environment["HTTPS_PROXY"] = httpsProxy.AbsoluteUri;
            startInfo.Environment["NO_PROXY"] = httpsProxy.Host;
        }
        var automationPipeName = enableAutomation ? $"nm-ui-{Guid.NewGuid():N}"[..32] : null;
        if (automationPipeName is not null)
        {
            startInfo.ArgumentList.Add("--automation-pipe");
            startInfo.ArgumentList.Add(automationPipeName);
        }

        var application = Application.Launch(startInfo);
        var automation = new UIA3Automation();
        try
        {
            // Let the polling deadline govern the test even when an individual provider stops responding.
            automation.TransactionTimeout = TimeSpan.FromSeconds(5);
            application.WaitWhileMainHandleIsMissing(TimeSpan.FromSeconds(15));
            var mainWindow = application.GetMainWindow(
                automation,
                TimeSpan.FromSeconds(15))
                ?? throw new InvalidOperationException(
                    "NoteManager did not expose a main window.");
            var session = new NoteManagerAppSession(
                application,
                automation,
                mainWindow,
                automationPipeName);
            session.WaitForByAutomationId("SearchBox");
            return session;
        }
        catch
        {
            automation.Dispose();
            if (!application.HasExited)
            {
                application.Kill();
            }

            application.Dispose();
            throw;
        }
    }

    public AutomationElement WaitForByAutomationId(
        string automationId,
        TimeSpan? timeout = null)
        => UiWait.UntilNotNull(
            () => MainWindow.FindFirstDescendant(conditionFactory =>
                conditionFactory.ByAutomationId(automationId)),
            $"automation id '{automationId}'",
            timeout);

    // Avalonia menus can be hosted in a separate popup window.
    public AutomationElement? FindInOpenWindows(string automationId)
        => _automation.GetDesktop().FindAllChildren(cf => cf.ByProcessId(_application.ProcessId))
            .Select(root => root.FindFirstDescendant(cf => cf.ByAutomationId(automationId)))
            .FirstOrDefault(element => element is not null);

    public Window WaitForWindow(string title, TimeSpan? timeout = null)
        => UiWait.UntilNotNull(
            () => FindTopLevelWindow(title),
            $"window '{title}'",
            timeout);

    public bool IsWindowOpen(string title) => FindTopLevelWindow(title) is not null;

    public bool OwnsPoint(System.Drawing.Point point) => OwnsWindow(WindowFromPoint(point));

    public System.Drawing.Rectangle ScreenBounds(nint handle) => _automation.FromHandle(handle).BoundingRectangle;

    public async Task<CheckBox> OpenPluginsDialogAsync(string pluginName)
    {
        var response = await SendAutomationCommandAsync("show-plugins");
        if (!string.Equals(response, "OK", StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"Could not open the Plugins dialog: {response}");
        }

        var dialog = WaitForWindow(PluginsDialogTitle);
        return UiWait.UntilNotNull(
            () => dialog
                .FindFirstDescendant(conditionFactory =>
                    conditionFactory
                        .ByAutomationId("PluginActivationToggle")
                        .And(conditionFactory.ByName(pluginName)))
                ?.AsCheckBox(),
            $"plugin activation toggle '{pluginName}'");
    }

    public async Task ToggleInfostackerAsync(bool enable)
    {
        var toggle = await OpenPluginsDialogAsync("Infostacker Sharing");
        if (toggle.IsChecked is not bool current || current == enable)
        {
            throw new InvalidOperationException($"Expected Infostacker Sharing to start with activation set to {!enable}.");
        }

        toggle.Toggle();
        UiWait.Until(() => toggle.IsEnabled && toggle.IsChecked == enable, "Infostacker activation to change");
        WaitForPluginsByAutomationId("ClosePluginsButton").AsButton().Invoke();
        UiWait.Until(() => FindTopLevelWindow(PluginsDialogTitle) is null, "Plugins dialog to close");
        WaitForShareVisibility(enable);
    }

    public void WaitForShareVisibility(bool visible)
        => UiWait.Until(
            () => (MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("ShareToolbarButton")) is not null) == visible,
            visible ? "Share to appear on the toolbar" : "Share to disappear from the toolbar");

    public AutomationElement WaitForPluginsByAutomationId(
        string automationId,
        TimeSpan? timeout = null)
        => UiWait.UntilNotNull(
            () => FindTopLevelWindow(PluginsDialogTitle)
                ?.FindFirstDescendant(conditionFactory =>
                    conditionFactory.ByAutomationId(automationId)),
            $"Plugins dialog automation id '{automationId}'",
            timeout);

    public AutomationElement WaitForPluginsByName(
        string name,
        TimeSpan? timeout = null)
        => UiWait.UntilNotNull(
            () => FindTopLevelWindow(PluginsDialogTitle)
                ?.FindFirstDescendant(conditionFactory =>
                    conditionFactory.ByName(name)),
            $"Plugins dialog element named '{name}'",
            timeout);

    public void SetSearchText(string value)
    {
        var searchBox = WaitForByAutomationId("SearchBox").AsTextBox();
        if (searchBox.IsReadOnly)
        {
            throw new InvalidOperationException("The search box is read-only.");
        }

        searchBox.Text = value;
    }

    public void TypeSearchAndPressEnter(string value)
    {
        MainWindow.Focus();
        var searchBox = WaitForByAutomationId("SearchBox").AsTextBox();
        searchBox.Focus();
        Keyboard.Type(value);
        Keyboard.Type(VirtualKeyShort.RETURN);
    }

    public void FocusSearchAndType(string value)
    {
        MainWindow.Focus();
        WaitForByAutomationId("SearchBox").AsTextBox().Focus();
        Keyboard.Type(value);
    }

    public void TypeWithoutRefocusing(string value)
        => Keyboard.Type(value);

    public void WaitForSearchText(string expectedText)
        => UiWait.Until(
            () => WaitForByAutomationId("SearchBox")
                .AsTextBox()
                .Text
                .Equals(expectedText, StringComparison.Ordinal),
            $"search text to be '{expectedText}'");

    public void WaitForNoteCount(int expectedCount)
        => WaitForElementText(
            "VisibleNoteCountText",
            $"{expectedCount:N0} notes");

    public void WaitForDisplayedNoteItems(int expectedCount)
    {
        var list = WaitForByAutomationId("NotesList").AsListBox();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        AutomationElement? pageUp = null;
        try
        {
            UiWait.Until(() =>
            {
                var items = list.Items;
                if (items.Length == expectedCount)
                    return true;

                // Avalonia only exposes realized rows to UI Automation. On smaller displays
                // verify the distinct fixture notes across pages once the count has settled.
                if (items.Length > expectedCount || items.Length == 0 ||
                    WaitForByAutomationId("VisibleNoteCountText").Name != $"{expectedCount:N0} notes")
                    return false;

                seen.UnionWith(items.Select(item => item.Name));
                if (seen.Count == expectedCount)
                    return true;

                var pageDown = list.FindFirstDescendant(cf => cf.ByAutomationId("PART_PageDownButton"));
                if (pageDown?.IsEnabled == true)
                {
                    pageUp = list.FindFirstDescendant(cf => cf.ByAutomationId("PART_PageUpButton"));
                    pageDown.AsButton().Invoke();
                }
                return false;
            }, $"notes list to contain {expectedCount:N0} items");
        }
        finally
        {
            // Return to the first page so subsequent selection checks can see the same rows.
            if (pageUp?.IsEnabled == true)
                pageUp.AsButton().Invoke();
        }
    }

    public void WaitForNoSearchResults()
        => WaitForElementText("NoSearchResultsText", "No notes found");

    public void WaitForSelectedTitle(string expectedTitle)
        => WaitForElementText("SelectedNoteTitle", expectedTitle);

    public void RenameSelectedNoteAndPressEnter(string fileName)
    {
        WaitForByAutomationId("SelectedNoteTitle").AsButton().Invoke();
        var editor = WaitForByAutomationId("SelectedNoteTitleEditor").AsTextBox();
        editor.Text = fileName;
        editor.Focus();
        Keyboard.Type(VirtualKeyShort.RETURN);
    }

    public void RenameSelectedNoteAndLeaveEditor(string fileName)
    {
        WaitForByAutomationId("SelectedNoteTitle").AsButton().Invoke();
        var editor = WaitForByAutomationId("SelectedNoteTitleEditor").AsTextBox();
        editor.Text = fileName;
        WaitForByAutomationId("SearchBox").AsTextBox().Focus();
    }

    public void WaitForIndexReady()
    {
        WaitForElementText("SearchIndexStatusText", "Full-text ready");
        WaitForSearchBoxEnabled(expected: true);
    }

    public void WaitForGitStatus(string expected)
        => WaitForElementText("GitStatusText", expected);

    public void WaitForSearchBoxEnabled(bool expected)
        => UiWait.Until(
            () => WaitForByAutomationId("SearchBox").IsEnabled == expected,
            $"search box enabled state to be {expected}");

    public void WaitForSearchBoxName(string expected)
        => UiWait.Until(
            () => WaitForByAutomationId("SearchBox").Name.Equals(
                expected,
                StringComparison.Ordinal),
            $"search box name to be '{expected}'");

    public void WaitForStatusContaining(string expectedText)
        => UiWait.Until(
            () => GetElementText(WaitForByAutomationId("StatusText"))
                .Contains(expectedText, StringComparison.OrdinalIgnoreCase),
            $"status text containing '{expectedText}'");

    public void WaitForSortButtonEnabled(bool expected)
        => UiWait.Until(
            () => WaitForByAutomationId("SortNotesButton").IsEnabled == expected,
            $"sort button enabled state to be {expected}");

    public Task<string?> ChangeFolderAsync(string path) => SendAutomationCommandAsync($"folder|{path}");

    public Task<string?> OpenShareAsync() => SendAutomationCommandAsync("open-share");

    public Task<string?> ShowPdfPickerAsync() => SendAutomationCommandAsync("show-pdf-picker");

    private async Task<string?> SendAutomationCommandAsync(string command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var client = new NamedPipeClientStream(".", _automationPipeName
            ?? throw new InvalidOperationException("Launch the app with automation enabled."),
            PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(timeout.Token).ConfigureAwait(false);
        using var writer = new StreamWriter(client, leaveOpen: true);
        using var reader = new StreamReader(client, leaveOpen: true);
        await writer.WriteLineAsync(command.AsMemory(), timeout.Token).ConfigureAwait(false);
        await writer.FlushAsync(timeout.Token).ConfigureAwait(false);
        return await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
    }

    public void SelectNote(string fileName)
    {
        SelectListItem("NotesList", fileName);
        // The row changes before asynchronous navigation has saved the
        // previous note and loaded the next one into the editor.
        WaitForSelectedTitle(fileName);
    }

    public ListBoxItem WaitForNoteItem(string fileName)
        => WaitForListItem(WaitForByAutomationId("NotesList").AsListBox(), fileName, "NotesList");

    public void SelectNavigationItem(string itemName)
        => SelectListItem("NavigationList", itemName);

    public ListBoxItem WaitForNavigationItem(string label)
        => WaitForListItem(WaitForByAutomationId("NavigationList").AsListBox(), label, "NavigationList");

    private void SelectListItem(string listId, string itemName)
    {
        var list = WaitForByAutomationId(listId).AsListBox();
        var item = WaitForListItem(list, itemName, listId);
        item.ScrollIntoView();
        item.Select();
        // Saving the previous note can rebuild and resort the list during selection.
        UiWait.Until(
            () => FindNamedListItem(list, itemName)?.IsSelected == true,
            $"item '{itemName}' to be selected");
    }

    private static ListBoxItem WaitForListItem(ListBox list, string itemName, string listId)
        => UiWait.UntilNotNull(
            () => FindNamedListItem(list, itemName),
            $"item '{itemName}' in '{listId}'");

    private static ListBoxItem? FindNamedListItem(ListBox list, string itemName)
        => FindContainingListBoxItem(
            list.FindFirstDescendant(conditionFactory =>
                conditionFactory.ByName(itemName)));

    public string DumpAutomationTree()
    {
        var builder = new System.Text.StringBuilder();
        var remaining = 500;
        WriteElement(MainWindow, builder, depth: 0, maxDepth: 7, ref remaining);
        return builder.ToString();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            if (!_application.HasExited
                && !_application.Close(killIfCloseFails: false))
            {
                _application.Kill();
            }
        }
        finally
        {
            _automation.Dispose();
            _application.Dispose();
        }
    }

    private void WaitForElementText(string automationId, string expectedText)
        => UiWait.Until(
            () => GetElementText(WaitForByAutomationId(automationId))
                .Equals(expectedText, StringComparison.Ordinal),
            $"'{automationId}' to display '{expectedText}'");

    private static string GetElementText(AutomationElement element)
        => element.ControlType == ControlType.Edit
            ? element.AsTextBox().Text
            : element.Name;

    private static void WriteElement(
        AutomationElement element,
        System.Text.StringBuilder builder,
        int depth,
        int maxDepth,
        ref int remaining)
    {
        if (remaining-- <= 0)
        {
            return;
        }

        builder
            .Append(' ', depth * 2)
            .Append(element.Properties.ControlType.ValueOrDefault)
            .Append(" Id='")
            .Append(element.Properties.AutomationId.ValueOrDefault)
            .Append("' Name='")
            .Append(element.Properties.Name.ValueOrDefault)
            .AppendLine("'");
        if (depth >= maxDepth)
        {
            return;
        }

        foreach (var child in element.FindAllChildren())
        {
            WriteElement(
                child,
                builder,
                depth + 1,
                maxDepth,
                ref remaining);
        }
    }

    private static ListBoxItem? FindContainingListBoxItem(
        AutomationElement? element)
    {
        while (element is not null
               && element.ControlType != ControlType.ListItem)
        {
            element = element.Parent;
        }

        return element?.AsListBoxItem();
    }

    private Window? FindTopLevelWindow(string title)
    {
        // Check the native caption and owner process before asking UI Automation for the dialog.
        var match = nint.Zero;
        var caption = new StringBuilder(title.Length + 2);
        EnumWindows((handle, _) =>
        {
            if (!OwnsWindow(handle) || !IsWindowVisible(handle))
            {
                return true;
            }

            caption.Clear();
            GetWindowText(handle, caption, caption.Capacity);
            if (!caption.ToString().Equals(title, StringComparison.Ordinal))
            {
                return true;
            }

            match = handle;
            return false;
        }, nint.Zero);

        return match == nint.Zero ? null : _automation.FromHandle(match).AsWindow();
    }

    private bool OwnsWindow(nint handle)
        => User32.GetWindowThreadProcessId(handle, out var processId) != 0
           && processId == _application.ProcessId;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsCallback(nint handle, nint parameter);

    [DllImport("user32.dll")]
    internal static extern nint WindowFromPoint(System.Drawing.Point point);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll", EntryPoint = "GetWindowTextW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowText(nint handle, StringBuilder caption, int capacity);
}
