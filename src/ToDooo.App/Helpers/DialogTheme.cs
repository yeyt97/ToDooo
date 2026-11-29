using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using ToDooo.Services;
using Windows.UI;

namespace ToDooo.Helpers;

/// <summary>
/// 把 ContentDialog 调成本应用的样子：跟随主题的亚克力底、圆角、描边、遮罩。
/// 这套设置原来在四个窗口里各抄了一遍，改一处颜色要改四处、还容易漏（设置页那份就漏过）。
/// </summary>
public static class DialogTheme
{
    /// <summary>按主题与底色模式给对话框上色；返回同一个实例，便于链式使用。</summary>
    public static ContentDialog Apply(
        ContentDialog dialog,
        ElementTheme theme,
        Appearance.TintMode tintMode)
    {
        dialog.RequestedTheme = theme;

        var dark = theme == ElementTheme.Dark;
        ThemePalette.ApplyTextControlPalette(dialog.Resources);
        dialog.Resources["ContentDialogBackground"] = ThemePalette.CreateDialogAcrylicBrush(dark, tintMode);
        dialog.Resources["ContentDialogBorderBrush"] = Application.Current.Resources["CardStrokeBrush"];
        dialog.Resources["ContentDialogCornerRadius"] = new CornerRadius(8);
        dialog.Resources["ContentDialogSmokeFill"] = new SolidColorBrush(Color.FromArgb(0x33, 0x00, 0x00, 0x00));
        return dialog;
    }

    /// <summary>沿用某个窗口已经生效的主题。</summary>
    public static ContentDialog Apply(ContentDialog dialog, FrameworkElement root, ThemeMode themeMode, int tintMode)
    {
        var theme = root.RequestedTheme != ElementTheme.Default
            ? root.RequestedTheme
            : Appearance.ToElementTheme(themeMode);

        return Apply(dialog, theme, TintOf(tintMode));
    }

    public static Appearance.TintMode TintOf(int tintMode) =>
        (Appearance.TintMode)Math.Clamp(tintMode, 0, Appearance.TintCount - 1);
}
