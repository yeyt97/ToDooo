using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using ToDooo.Models;
using ToDooo.Helpers;

namespace ToDooo;

public sealed partial class MainWindow
{
    private void TodoTitle_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!HasMultiSelection && sender is TextBlock { DataContext: TodoItem item } title)
        {
            e.Handled = true;
            InlineTitleEditor.Start(title, value => ViewModel.Rename(item, value));
        }
    }

    private void SubtaskTitle_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (!HasMultiSelection && sender is TextBlock { DataContext: SubtaskItem subtask } title &&
            FindOwnerTodo(title) is { } owner)
        {
            e.Handled = true;
            InlineTitleEditor.Start(title, value => ViewModel.RenameSubtask(owner, subtask, value));
        }
    }
}
