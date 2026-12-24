using System.Collections.Specialized;
using System.Drawing;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using Forms = System.Windows.Forms;

namespace NoteManager.Desktop.UiTests.Infrastructure;

internal static class AttachmentInput
{
    public static void ChooseFiles(NoteManagerAppSession app, params string[] paths)
    {
        app.WaitForByAutomationId("ImportAttachmentsButton").AsButton().Invoke();
        ChooseInPicker(app, "Import attachments", paths);
    }

    public static async Task ImportPdfDocumentAsync(NoteManagerAppSession app, string path)
    {
        var response = await app.ShowPdfPickerAsync();
        if (response != "OK")
        {
            throw new InvalidOperationException($"Could not open the PDF document picker: {response}");
        }
        ChooseInPicker(app, "Import PDF documents", path);
    }

    private static void ChooseInPicker(NoteManagerAppSession app, string title, params string[] paths)
    {
        var picker = app.WaitForWindow(title);
        try
        {
            // Use the native control ID so the test also works with localized Windows dialogs.
            var input = UiWait.UntilNotNull(() =>
            {
                var host = picker.FindFirstDescendant(cf => cf.ByAutomationId("FileNameControlHost"))
                    ?? picker.FindFirstDescendant(cf => cf.ByAutomationId("1148"));
                return host?.ControlType == ControlType.Edit ? host.AsTextBox()
                    : host?.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit))?.AsTextBox();
            }, "file name in the Windows picker", TimeSpan.FromSeconds(5));
            // Windows resolves a quoted multi-selection relative to the folder displayed in the picker.
            var folder = paths.Select(Path.GetDirectoryName).Distinct().Single()!;
            EnterName(folder);
            UiWait.Until(() =>
            {
                var names = picker.FindAllDescendants(cf => cf.ByControlType(ControlType.ListItem))
                    .Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return paths.All(path => names.Contains(Path.GetFileName(path))
                    || names.Contains(Path.GetFileNameWithoutExtension(path)));
            }, "the requested files in the temporary source folder", TimeSpan.FromSeconds(8));
            EnterName(string.Join(" ", paths.Select(path => $"\"{Path.GetFileName(path)}\"")));
            UiWait.Until(() => !app.IsWindowOpen(title), $"the {title} picker to close", TimeSpan.FromSeconds(10));

            void EnterName(string value)
            {
                input.Focus();
                input.Text = value;
                UiWait.Until(() => input.Text == value, "picker file name", TimeSpan.FromSeconds(3));
                // Windows can expose IDOK as either a button or a split button.
                UiWait.UntilNotNull(() => picker.FindFirstDescendant(cf => cf.ByAutomationId("1")
                    .And(cf.ByControlType(ControlType.Button).Or(cf.ByControlType(ControlType.SplitButton)))),
                    "the file picker's Open button").AsButton().Invoke();
            }
        }
        finally
        {
            if (app.IsWindowOpen(title))
            {
                picker.Close();
            }
        }
    }

    public static void DropFiles(NoteManagerAppSession app, AutomationElement target, params string[] paths)
    {
        app.MainWindow.Focus();
        if (target is ListBoxItem row)
        {
            row.ScrollIntoView();
        }
        var bounds = Rectangle.Intersect(target.BoundingRectangle, app.MainWindow.BoundingRectangle);
        var center = Center(bounds);

        // Run the drag source on its own STA so the test thread can perform the mouse gesture.
        var ready = new TaskCompletionSource<nint>();
        var started = new TaskCompletionSource();
        var canCopy = new TaskCompletionSource();
        var result = new TaskCompletionSource<Forms.DragDropEffects>();
        var sourceThread = new Thread(ShowDragSource) { IsBackground = true };
        sourceThread.SetApartmentState(ApartmentState.STA);
        var previous = Mouse.Position;
        sourceThread.Start();
        try
        {
            var handle = ready.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            // Use screen coordinates from UI Automation for both windows, including on scaled displays.
            var start = Center(app.ScreenBounds(handle));
            UiWait.Until(() => NoteManagerAppSession.WindowFromPoint(start) == handle,
                "the test drag source to be visible", TimeSpan.FromSeconds(3));
            if (!app.OwnsPoint(center))
            {
                throw new InvalidOperationException("NoteManager is not under the drop point.");
            }

            Mouse.MoveTo(start);
            if (NoteManagerAppSession.WindowFromPoint(Mouse.Position) != handle)
            {
                throw new InvalidOperationException("The drag source is obscured.");
            }
            Mouse.Down(MouseButton.Left);
            try
            {
                UiWait.Until(() => started.Task.IsCompleted, "the mouse press on the file source", TimeSpan.FromSeconds(3));
                Mouse.MoveTo(center);
                UiWait.Until(() => canCopy.Task.IsCompleted || result.Task.IsCompleted,
                    "the drop target to allow a copy", TimeSpan.FromSeconds(5));
            }
            finally
            {
                Mouse.Up(MouseButton.Left);
            }
            var effect = result.Task.WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
            if (effect != Forms.DragDropEffects.Copy)
            {
                throw new InvalidOperationException($"The drop target did not accept the files ({effect}).");
            }
        }
        finally
        {
            Mouse.Position = previous;
            sourceThread.Join(TimeSpan.FromSeconds(2));
        }

        static Point Center(Rectangle rectangle) => new(
            rectangle.Left + rectangle.Width / 2, rectangle.Top + rectangle.Height / 2);

        void ShowDragSource()
        {
            try
            {
                Forms.Application.OleRequired();
                using var source = new Forms.Form
                {
                    FormBorderStyle = Forms.FormBorderStyle.None,
                    StartPosition = Forms.FormStartPosition.Manual,
                    Bounds = new Rectangle(center.X + 120, center.Y - 20, 100, 40),
                    ShowInTaskbar = false,
                    TopMost = true
                };
                using var button = new Forms.Button { Text = "Test files", Dock = Forms.DockStyle.Fill };
                source.Controls.Add(button);
                var files = new StringCollection();
                files.AddRange(paths);
                var data = new Forms.DataObject();
                data.SetFileDropList(files);
                source.Shown += (_, _) =>
                {
                    source.Activate();
                    source.BringToFront();
                    ready.TrySetResult(button.Handle);
                };
                button.QueryContinueDrag += (_, e) =>
                {
                    var point = Mouse.Position;
                    if (e.EscapePressed)
                    {
                        result.TrySetException(new InvalidOperationException("Windows cancelled the drag because Escape was pressed."));
                    }
                    if (e.Action == Forms.DragAction.Drop && (!bounds.Contains(point) || !app.OwnsPoint(point)))
                    {
                        e.Action = Forms.DragAction.Cancel;
                    }
                };
                button.GiveFeedback += (_, e) =>
                {
                    if (e.Effect == Forms.DragDropEffects.Copy && bounds.Contains(Mouse.Position))
                    {
                        canCopy.TrySetResult();
                    }
                };
                button.MouseDown += (_, _) =>
                {
                    started.TrySetResult();
                    result.TrySetResult(button.DoDragDrop(data, Forms.DragDropEffects.Copy));
                    source.Close();
                };
                using var timeout = new Forms.Timer { Interval = 10000 };
                timeout.Tick += (_, _) => source.Close();
                timeout.Start();
                Forms.Application.Run(source);
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
                result.TrySetException(exception);
            }
        }
    }
}
