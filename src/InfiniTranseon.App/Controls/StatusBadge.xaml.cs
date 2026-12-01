using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace InfiniTranseon.App.Controls;

/// <summary>Text-plus-icon status chip; never communicates state by color alone.</summary>
public sealed partial class StatusBadge : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(StatusBadge), new PropertyMetadata(string.Empty, OnVisualChanged));

    public static readonly DependencyProperty SeverityProperty = DependencyProperty.Register(
        nameof(Severity), typeof(StatusSeverity), typeof(StatusBadge), new PropertyMetadata(StatusSeverity.Neutral, OnVisualChanged));

    public StatusBadge()
    {
        InitializeComponent();
        Loaded += (_, _) => UpdateVisual();
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public StatusSeverity Severity
    {
        get => (StatusSeverity)GetValue(SeverityProperty);
        set => SetValue(SeverityProperty, value);
    }

    private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => ((StatusBadge)d).UpdateVisual();

    private void UpdateVisual()
    {
        var (state, glyph) = Severity switch
        {
            StatusSeverity.Success => ("Success", ""),
            StatusSeverity.Warning => ("Warning", ""),
            StatusSeverity.Critical => ("Critical", ""),
            StatusSeverity.Info => ("Info", ""),
            _ => ("Neutral", ""),
        };
        Label.Text = Text;
        Glyph.Glyph = glyph;
        VisualStateManager.GoToState(this, state, false);
        AutomationProperties.SetName(this, Text);
    }
}
