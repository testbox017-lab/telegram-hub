using System.Windows.Controls.Primitives;
using System.Windows.Markup;

namespace Hub.App;

/// <summary>Вкладки с подчёркиванием и переключатель журнала: готовых таких в теме Windows нет.</summary>
public static class Styles
{
    private const string Ns = "xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\"";

    public static readonly Style Tab = (Style)XamlReader.Parse($$"""
        <Style {{Ns}} TargetType="RadioButton">
          <Setter Property="Template"><Setter.Value>
            <ControlTemplate TargetType="RadioButton">
              <Grid Background="Transparent" Cursor="Hand">
                <ContentPresenter Margin="16,8,16,12" VerticalAlignment="Center" />
                <Border x:Name="Line" Height="3" CornerRadius="1.5" Margin="10,0" VerticalAlignment="Bottom" Visibility="Hidden" Background="{DynamicResource AccentFillColorDefaultBrush}" />
              </Grid>
              <ControlTemplate.Triggers>
                <Trigger Property="IsChecked" Value="True"><Setter TargetName="Line" Property="Visibility" Value="Visible" /></Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
          </Setter.Value></Setter>
        </Style>
        """);

    public static readonly Style Segment = (Style)XamlReader.Parse($$"""
        <Style {{Ns}} TargetType="RadioButton">
          <Setter Property="Foreground" Value="{DynamicResource TextFillColorSecondaryBrush}" />
          <Setter Property="Template"><Setter.Value>
            <ControlTemplate TargetType="RadioButton">
              <Border x:Name="Back" Background="Transparent" CornerRadius="4" Padding="12,4" Cursor="Hand">
                <ContentPresenter VerticalAlignment="Center" TextElement.Foreground="{TemplateBinding Foreground}" />
              </Border>
              <ControlTemplate.Triggers>
                <Trigger Property="IsMouseOver" Value="True"><Setter TargetName="Back" Property="Background" Value="{DynamicResource SubtleFillColorSecondaryBrush}" /></Trigger>
                <Trigger Property="IsChecked" Value="True">
                  <Setter TargetName="Back" Property="Background" Value="{DynamicResource ControlFillColorDefaultBrush}" />
                  <Setter Property="Foreground" Value="{DynamicResource TextFillColorPrimaryBrush}" />
                </Trigger>
              </ControlTemplate.Triggers>
            </ControlTemplate>
          </Setter.Value></Setter>
        </Style>
        """);

    /// <summary>Кружок состояния.</summary>
    public static System.Windows.Shapes.Ellipse Dot(string brush = "SystemFillColorSuccessBrush")
    {
        var e = new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center };
        e.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, brush);
        return e;
    }

    /// <summary>Число на цветной плашке.</summary>
    public static (Border Badge, TextBlock Text) Badge()
    {
        var t = Ui.Text("", 11, true, "TextOnAccentFillColorPrimaryBrush");
        var b = new Border { Child = t, CornerRadius = new(8), Padding = new(7, 0, 7, 1), Height = 16, VerticalAlignment = VerticalAlignment.Center };
        b.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
        return (b, t);
    }
}
