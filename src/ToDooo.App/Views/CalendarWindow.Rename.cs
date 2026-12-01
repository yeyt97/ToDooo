using Microsoft.UI.Xaml.Controls;
using ToDooo.Helpers;

namespace ToDooo.Views;

public sealed partial class CalendarWindow
{
    private static void EnableTitleDoubleClick(TextBlock title, Func<Task> edit)
    {
        // Reserve title taps for editing; the rest of the card still opens the preview.
        title.Tapped += (_, args) => args.Handled = true;
        title.DoubleTapped += async (_, args) =>
        {
            args.Handled = true;
            await edit();
        };
    }

    private void EnableEntryTitleEditing(TextBlock title, CalendarEntry entry)
    {
        EnableTitleDoubleClick(title, () =>
        {
            InlineTitleEditor.Start(title, value =>
            {
                if (entry.Subtask is { } subtask)
                {
                    _viewModel?.RenameSubtask(entry.Parent, subtask, value);
                }
                else
                {
                    _viewModel?.Rename(entry.Parent, value);
                }
            });
            return Task.CompletedTask;
        });
    }
}
