using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

namespace DeskBox.Controls;

public sealed partial class SettingsMetricEditor : UserControl
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(double), typeof(SettingsMetricEditor),
        new PropertyMetadata(double.NaN, static (sender, _) => ((SettingsMetricEditor)sender).RefreshValue()));

    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public SettingsMetricKind Metric { get; set; }

    private SettingsMetric _spec;
    private bool _syncing;

    public SettingsMetricEditor()
    {
        InitializeComponent();
        Loaded += Editor_Loaded;
        RegisterPropertyChangedCallback(AutomationProperties.NameProperty,
            static (sender, _) => ((SettingsMetricEditor)sender).RefreshLabels());
        ValueHost.AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler(ResetValue), handledEventsToo: true);
    }

    private void Editor_Loaded(object sender, RoutedEventArgs e)
    {
        _spec = SettingsMetric.For(Metric);
        _syncing = true;
        try
        {
            Input.Maximum = _spec.Maximum;
            Input.Minimum = _spec.Minimum;
            Input.SmallChange = _spec.Step;
            Input.LargeChange = 5 * _spec.Step;
            Decrease.Visibility = Increase.Visibility = _spec.IsPercent ? Visibility.Collapsed : Visibility.Visible;
            Track.Visibility = _spec.IsPercent ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumnSpan(ValueHost, _spec.IsPercent ? 2 : 1);
            if (_spec.IsPercent)
            {
                Track.StepFrequency = Track.SmallChange = _spec.Step;
                Track.LargeChange = _spec.Step * 5;
            }
        }
        finally
        {
            _syncing = false;
        }
        RefreshLabels();
        RefreshValue();
    }

    private void RefreshLabels()
    {
        string name = AutomationProperties.GetName(this);
        AutomationProperties.SetName(Input, name + " (" + _spec.Unit + ")");
        AutomationProperties.SetName(Track, name);
    }

    private void RefreshValue()
    {
        if (_spec.Step == 0 || !double.IsFinite(Value)) return;

        double number = _spec.DisplayValue(Value);
        _syncing = true;
        try
        {
            if (Input.Value != number) Input.Value = number;
            if (_spec.IsPercent && Track.Value != number) Track.Value = number;
            ValueText.Text = _spec.IsPercent ? $"{number:0}%" : $"{number:0.#} {_spec.Unit}";
            Decrease.IsEnabled = number > _spec.Minimum;
            Increase.IsEnabled = number < _spec.Maximum;
        }
        finally
        {
            _syncing = false;
        }
    }

    private void Commit(double input)
    {
        if (_syncing || !IsLoaded || !double.IsFinite(Value)) return;
        double next = _spec.FromInput(input, Value);
        if (Math.Abs(next - Value) > 0.000001)
            Value = next;
        else
            RefreshValue(); // Blank or off-step edits can normalize back to the current value.
    }

    private void Step_Click(object sender, RoutedEventArgs e)
    {
        double increment = (RepeatButton)sender == Increase ? _spec.Step : -_spec.Step;
        Commit(_spec.DisplayValue(Value) + increment);
    }

    private void Track_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) => Commit(e.NewValue);

    private void Input_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) => Commit(args.NewValue);

    private void ResetValue(object sender, DoubleTappedRoutedEventArgs e)
    {
        e.Handled = true;
        Commit(_spec.DisplayValue(_spec.DefaultValue));
    }

    private void Input_GotFocus(object sender, RoutedEventArgs e)
    {
        Readout.Visibility = Visibility.Collapsed;
        Input.Opacity = 1;
    }

    private void Input_LostFocus(object sender, RoutedEventArgs e)
    {
        Input.Opacity = 0;
        Readout.Visibility = Visibility.Visible;
    }
}
