using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using WpfButton = System.Windows.Controls.Button;
using WpfTextBox = System.Windows.Controls.TextBox;

namespace PCRefresh.Client;

public sealed class PairingCodeWindow : Window
{
    private readonly WpfTextBox _codeBox = new();

    public string PairingCode { get; private set; } = string.Empty;

    public PairingCodeWindow()
    {
        Title = "输入配对码";
        Width = 360;
        Height = 210;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;

        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = "请输入旧机 Agent 窗口显示的 6 位配对码",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        _codeBox.MaxLength = 6;
        _codeBox.FontSize = 24;
        _codeBox.HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center;
        _codeBox.PreviewTextInput += (_, e) => e.Handled = !Regex.IsMatch(e.Text, "^[0-9]+$");
        System.Windows.DataObject.AddPastingHandler(_codeBox, OnPaste);
        root.Children.Add(_codeBox);

        var buttons = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        var ok = new WpfButton { Content = "确认连接", Width = 100, Height = 32, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new WpfButton { Content = "取消", Width = 80, Height = 32 };
        ok.Click += (_, _) => Confirm();
        cancel.Click += (_, _) => DialogResult = false;
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);

        Content = root;
        Loaded += (_, _) => _codeBox.Focus();
    }

    private void Confirm()
    {
        var code = DigitsOnly(_codeBox.Text);
        if (code.Length != 6)
        {
            System.Windows.MessageBox.Show("配对码必须是 6 位数字。", "配对码", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        PairingCode = code;
        DialogResult = true;
    }

    private void OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (!e.DataObject.GetDataPresent(System.Windows.DataFormats.Text))
        {
            e.CancelCommand();
            return;
        }

        var text = e.DataObject.GetData(System.Windows.DataFormats.Text)?.ToString() ?? string.Empty;
        _codeBox.Text = DigitsOnly(text)[..Math.Min(6, DigitsOnly(text).Length)];
        _codeBox.CaretIndex = _codeBox.Text.Length;
        e.CancelCommand();
    }

    private static string DigitsOnly(string text)
    {
        return new string(text.Where(char.IsDigit).Take(6).ToArray());
    }
}
