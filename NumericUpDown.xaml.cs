using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Dynamo;

public partial class NumericUpDown : UserControl
{
    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
        nameof(Minimum), typeof(int), typeof(NumericUpDown), new PropertyMetadata(0, BoundsChanged));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
        nameof(Maximum), typeof(int), typeof(NumericUpDown), new PropertyMetadata(4, BoundsChanged));
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(int), typeof(NumericUpDown),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged, CoerceValue));

    public int Minimum { get => (int)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public int Maximum { get => (int)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public int Value { get => (int)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public event RoutedPropertyChangedEventHandler<int>? ValueChanged;

    public NumericUpDown() { InitializeComponent(); UpdateDisplay(); }
    static object CoerceValue(DependencyObject d, object value)
    {
        var control = (NumericUpDown)d;
        return Math.Clamp((int)value, control.Minimum, Math.Max(control.Minimum, control.Maximum));
    }
    static void BoundsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        d.CoerceValue(ValueProperty);
        ((NumericUpDown)d).UpdateDisplay();
    }
    static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var control = (NumericUpDown)d;
        control.UpdateDisplay();
        control.ValueChanged?.Invoke(control, new RoutedPropertyChangedEventArgs<int>((int)e.OldValue, (int)e.NewValue));
    }
    void UpdateDisplay()
    {
        if (ValueText is null) return;
        ValueText.Text = Value.ToString();
        UpButton.IsEnabled = Value < Math.Max(Minimum, Maximum);
        DownButton.IsEnabled = Value > Minimum;
    }
    void IncreaseClick(object sender, RoutedEventArgs e) { Focus(); if (Value < Maximum) SetCurrentValue(ValueProperty, Value + 1); }
    void DecreaseClick(object sender, RoutedEventArgs e) { Focus(); if (Value > Minimum) SetCurrentValue(ValueProperty, Value - 1); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Up) { IncreaseClick(this, e); e.Handled = true; }
        else if (e.Key == Key.Down) { DecreaseClick(this, e); e.Handled = true; }
    }
}
