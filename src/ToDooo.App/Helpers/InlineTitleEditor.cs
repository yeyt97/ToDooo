using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace ToDooo.Helpers;

internal static class InlineTitleEditor
{
    private static Action? _commitActive;
    internal static TextBlock? ActiveTitle { get; private set; }

    internal static void CommitActive() => _commitActive?.Invoke();

    internal static void Start(TextBlock title, Action<string> save)
    {
        if (title.Parent is not Panel host || title.Visibility != Visibility.Visible)
        {
            return;
        }

        _commitActive?.Invoke();

        var editor = new TextBox
        {
            Text = title.Text,
            FontSize = title.FontSize,
            Padding = new Thickness(0),
            MinWidth = 0,
            MinHeight = 22,
            Style = (Style)Application.Current.Resources["AddTextBoxStyle"],
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(editor, "标题");
        Grid.SetColumn(editor, Grid.GetColumn(title));
        var completed = false;
        var composing = false;
        var root = title.XamlRoot?.Content;
        PointerEventHandler? outsidePressHandler = null;
        Action? commitAction = null;

        void Finish(bool commit)
        {
            if (completed) return;
            completed = true;
            if (ReferenceEquals(_commitActive, commitAction))
            {
                _commitActive = null;
                ActiveTitle = null;
            }

            if (root is not null && outsidePressHandler is not null)
            {
                root.RemoveHandler(UIElement.PointerPressedEvent, outsidePressHandler);
            }

            var value = editor.Text;
            host.Children.Remove(editor);
            title.Visibility = Visibility.Visible;
            if (commit) save(value);
        }

        commitAction = () => Finish(commit: true);
        _commitActive = commitAction;
        ActiveTitle = title;

        if (root is not null)
        {
            outsidePressHandler = (_, args) =>
            {
                if (!IsInside(args.OriginalSource as DependencyObject, editor))
                {
                    Finish(commit: true);
                }
            };
            root.AddHandler(UIElement.PointerPressedEvent, outsidePressHandler, handledEventsToo: true);
        }

        editor.TextCompositionStarted += (_, _) => composing = true;
        editor.TextCompositionEnded += (_, _) => composing = false;
        editor.KeyDown += (_, args) =>
        {
            if (composing) return;
            if (args.Key is VirtualKey.Enter or VirtualKey.Escape)
            {
                args.Handled = true;
                Finish(args.Key == VirtualKey.Enter);
            }
        };
        editor.LostFocus += (_, _) => Finish(commit: true);
        editor.Unloaded += (_, _) => Finish(commit: false);
        host.Children.Insert(host.Children.IndexOf(title), editor);
        title.Visibility = Visibility.Collapsed;
        if (editor.Focus(FocusState.Programmatic)) editor.SelectAll();
        else Finish(commit: false);
    }

    private static bool IsInside(DependencyObject? source, DependencyObject target)
    {
        var current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, target))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }
}
