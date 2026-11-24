using System.Windows;
using System.Windows.Controls;

namespace Bilbo.Dialogs;

/// <summary>Small single-line prompt used for copy/move targets, rename, new folder, etc.</summary>
public sealed class InputDialog : Window
{
    readonly TextBox box;

    InputDialog(string title, string prompt, string text, int selStart, int selLength)
    {
        Title = title;
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });

        box = new TextBox { Text = text };
        root.Children.Add(box);

        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 96, Margin = new Thickness(0, 0, 8, 0) };
        ok.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 96 };
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0),
        };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        Content = root;

        Loaded += (_, _) =>
        {
            box.Focus();
            if (selLength < 0) box.SelectAll();
            else box.Select(selStart, selLength);
        };
    }

    /// <returns>The entered text, or null if cancelled.</returns>
    public static string? Ask(Window owner, string title, string prompt, string text, int selStart = 0, int selLength = -1)
    {
        var dialog = new InputDialog(title, prompt, text, selStart, selLength) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.box.Text : null;
    }
}
