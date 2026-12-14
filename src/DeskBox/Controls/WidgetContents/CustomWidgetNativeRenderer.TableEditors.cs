using System.Globalization;
using System.Text.Json;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class CustomWidgetNativeRenderer
{
    private delegate Task<bool> SaveTableRows(IReadOnlyList<CustomWidgetRecord> rows, CustomWidgetRecord? original);

    private TextBlock TableText(string value, bool secondary = false, CustomWidgetTableColumnSpec? col = null)
    {
        var text = new TextBlock
        {
            Text = value, FontSize = secondary ? CaptionFontSize : BodyFontSize,
            Foreground = ResolveForegroundBrush(secondary ? "secondary" : "default"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
            TextAlignment = col?.Align switch
            {
                "right" or "end" => TextAlignment.Right,
                "center" or "middle" => TextAlignment.Center,
                _ => TextAlignment.Left
            }
        };
        if (col?.Numeric == true || col?.Align == "right") SetTabularNumerals(text);
        if (!string.IsNullOrWhiteSpace(value)) ToolTipService.SetToolTip(text, value);
        return text;
    }

    private Button TableButton(string label, string hint)
    {
        var button = new Button
        {
            Content = label, Padding = new Thickness(5, 3, 5, 3),
            MinWidth = 28, MinHeight = 28, FontSize = CaptionFontSize, IsEnabled = !_isNodeSelectionEnabled
        };
        ToolTipService.SetToolTip(button, hint);
        AutomationProperties.SetName(button, hint);
        button.Tapped += (_, e) => e.Handled = true;
        return button;
    }

    private FrameworkElement TableCell(CustomWidgetTableColumnSpec col, string value, CustomWidgetEvaluationContext ctx,
        CustomWidgetNodeSpec spec, bool editable, CustomWidgetRecord record, SaveTableRows save)
    {
        var label = TableText(value, false, col);
        if (spec.FontSize is > 0) label.FontSize = SnapLegacyFontSizeToHostTier(spec.FontSize.Value);
        if (!string.IsNullOrEmpty(col.Color)) label.Foreground = ResolveAnyColorBrush(col.Color, ctx, "default");
        string header = CustomWidgetExpressionEvaluator.Interpolate(col.Header, ctx);

        var snapshot = editable && col.CellType is "checkbox" or "status" ? record.Clone() : null;
        async Task CommitCell(string raw, FrameworkElement anchor, Action? revert = null)
        {
            var next = snapshot!.Clone();
            next.Fields[col.Field] = raw;
            if (!await save([next], snapshot))
            {
                revert?.Invoke();
                ShowTableMessage(anchor, Tr("CustomWidget.Table.Conflict"));
            }
        }

        if (col.CellType == "checkbox")
        {
            bool checkedValue = record.GetField(col.Field).ToLowerInvariant() is "1" or "true";
            var check = new CheckBox { IsEnabled = editable, IsChecked = checkedValue, MinWidth = 24, MinHeight = 26 };
            AutomationProperties.SetName(check, header);
            check.Tapped += (_, e) => e.Handled = true;
            check.Click += (_, _) => FireAndForgetSafeUi(() =>
                CommitCell(check.IsChecked == true ? "true" : "false", check, () => check.IsChecked = checkedValue));
            return check;
        }
        if (col.CellType == "status")
        {
            string tone = string.IsNullOrWhiteSpace(col.Color) ? "subtle" :
                CustomWidgetExpressionEvaluator.Interpolate(col.Color, ctx);
            if (editable && col.Choices.Count > 0)
            {
                var picker = TableButton(value, header);
                picker.Content = label;
                picker.Background = ResolveCardBackground(tone);
                picker.BorderThickness = new Thickness(0);
                picker.HorizontalAlignment = HorizontalAlignment.Stretch;
                var menu = new MenuFlyout();
                foreach (string option in col.Choices)
                {
                    var item = new MenuFlyoutItem { Text = TableChoiceLabel(col, option, ctx) };
                    item.Click += (_, _) => FireAndForgetSafeUi(() => CommitCell(option, picker));
                    menu.Items.Add(item);
                }
                picker.Flyout = menu;
                return picker;
            }
            return new Border { Child = label, CornerRadius = CornerMedium, Padding = new Thickness(6, 2, 6, 2),
                Background = ResolveCardBackground(tone), HorizontalAlignment = HorizontalAlignment.Left };
        }
        if (col.CellType == "progress" && WidgetTableData.TryNumber(record.GetField(col.Field), out decimal n))
        {
            var stack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(label);
            stack.Children.Add(new ProgressBar { Minimum = 0, Maximum = 100, Value = Math.Clamp((double)n, 0, 100) });
            return stack;
        }
        return label;
    }

    private void ShowTableMessage(FrameworkElement anchor, string message)
    {
        if (anchor.XamlRoot is null) return;
        new Flyout { Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 240 } }.ShowAt(anchor);
    }

    private void ShowTableEditor(FrameworkElement anchor, IReadOnlyList<CustomWidgetTableColumnSpec> columns,
        CustomWidgetEvaluationContext ctx, CustomWidgetRecord? record, SaveTableRows? save)
    {
        var manifestAtOpen = _viewModel.Manifest;
        var original = record?.Clone();
        var panel = new StackPanel { Spacing = 7 };
        var inputs = new List<(CustomWidgetTableColumnSpec Col, Func<string> Read)>();
        foreach (var col in columns)
        {
            string header = CustomWidgetExpressionEvaluator.Interpolate(col.Header, ctx);
            string value = record?.GetField(col.Field) ?? "";
            if (!col.Editable || save is null)
            {
                if (record is null) continue;
                panel.Children.Add(TableText(header, true));
                var text = TableText(string.IsNullOrWhiteSpace(col.Format)
                    ? col.CellType == "status" ? TableChoiceLabel(col,value,ctx) : WidgetTableData.Display(col, value, TableCulture(ctx.CultureName))
                    : CustomWidgetExpressionEvaluator.Interpolate(col.Format, ctx));
                text.TextWrapping = TextWrapping.Wrap;
                text.MaxLines = 0;
                text.IsTextSelectionEnabled = true;
                panel.Children.Add(text);
                continue;
            }

            if (col.CellType == "checkbox")
            {
                var check = new CheckBox { Content = header, IsChecked = value.ToLowerInvariant() is "true" or "1" };
                inputs.Add((col, () => check.IsChecked == true ? "true" : "false"));
                panel.Children.Add(check);
            }
            else if (col.CellType == "status" && col.Choices.Count > 0)
            {
                var picker = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
                foreach (var option in col.Choices) picker.Items.Add(TableChoiceLabel(col, option, ctx));
                picker.SelectedIndex = record is null ? 0 : col.Choices.ToList().IndexOf(value);
                inputs.Add((col, () => picker.SelectedIndex >= 0 ? col.Choices[picker.SelectedIndex] : value));
                panel.Children.Add(picker);
            }
            else
            {
                var input = new TextBox { Text = value, Header = header, PlaceholderText = col.CellType switch
                    {
                        "date" => "yyyy-MM-dd", "percent" or "progress" => "0–100", _ => ""
                    } };
                AttachHostKeyboardInputActivation(input);
                inputs.Add((col, () => input.Text));
                panel.Children.Add(input);
            }
        }

        var error = TableAlert(panel);
        var flyout = TableFlyout(panel, anchor);
        if (inputs.Count > 0 && save is not null)
        {
            var submit = TableButton(Tr("Common.Save"), Tr("Common.Save"));
            submit.Click += (_, _) => FireAndForgetSafeUi(async () =>
            {
                if (!ReferenceEquals(_viewModel.Manifest, manifestAtOpen)) return;
                var row = original?.Clone() ?? new CustomWidgetRecord();
                bool any = false;
                foreach (var (column, read) in inputs)
                {
                    if (!WidgetTableData.TryNormalize(column, read(), out var normalized))
                    {
                        error.Text = Tr("CustomWidget.Table.Invalid") + " · " + CustomWidgetExpressionEvaluator.Interpolate(column.Header, ctx);
                        return;
                    }
                    any |= normalized.Length > 0;
                    if (original is null || normalized != original.GetField(column.Field)) row.Fields[column.Field] = normalized;
                }
                if (!any) { error.Text = Tr("CustomWidget.Table.Invalid"); return; }
                submit.IsEnabled = false;
                if (await save([row], original)) flyout.Hide();
                else { error.Text = Tr("CustomWidget.Table.Conflict"); submit.IsEnabled = true; }
            });
            panel.Children.Add(submit);
        }
        flyout.ShowAt(anchor);
    }

    private TextBlock TableAlert(StackPanel panel)
    {
        var alert = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = CaptionFontSize };
        panel.Children.Add(alert);
        return alert;
    }

    private Flyout TableFlyout(StackPanel panel, FrameworkElement anchor)
    {
        double width = anchor.XamlRoot?.Size.Width ?? 340;
        var flyout = new Flyout { Content = new ScrollViewer
        {
            Width = Math.Clamp(width - 56, 150, 340),
            MaxHeight = Math.Clamp((anchor.XamlRoot?.Size.Height ?? 420) - 60, 100, 440),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = panel
        }};
        flyout.Opened += (_, _) => BeginInteractiveSession(flyout);
        flyout.Closed += (_, _) => EndInteractiveSession(flyout);
        return flyout;
    }

    // Option IDs stay stable across language changes, including in filters and persisted edits.
    private static string TableChoiceLabel(CustomWidgetTableColumnSpec col, string option, CustomWidgetEvaluationContext ctx) =>
        ctx.I18n.TryGetValue(col.Field + "_" + option,out var label) ? label : option;

    private void ShowTableFilters(FrameworkElement anchor, IReadOnlyList<CustomWidgetTableColumnSpec> columns,
        IReadOnlyList<WidgetTableFilter> active, CustomWidgetEvaluationContext ctx, Action<IReadOnlyList<WidgetTableFilter>> apply)
    {
        var panel = new StackPanel { Spacing = 8 };
        var inputs = new List<Func<WidgetTableFilter>>();
        foreach (var column in columns)
        {
            string header = CustomWidgetExpressionEvaluator.Interpolate(column.Header, ctx);
            var prior = active.FirstOrDefault(x => x.Column == column) ?? new WidgetTableFilter(column, "", "");
            if (column.CellType == "checkbox" || (column.CellType == "status" && column.Choices.Count > 0))
            {
                IReadOnlyList<string> options = column.CellType == "checkbox" ? ["true", "false"] : column.Choices;
                var picker = new ComboBox { Header = header, HorizontalAlignment = HorizontalAlignment.Stretch };
                picker.Items.Add(Tr("Search.Tab.All"));
                foreach (string option in options) picker.Items.Add(TableChoiceLabel(column, option, ctx));
                picker.SelectedIndex = prior.Lower.Length == 0 ? 0 : options.ToList().IndexOf(prior.Lower) + 1;
                inputs.Add(() => new(column, picker.SelectedIndex > 0 ? options[picker.SelectedIndex - 1] : "", ""));
                panel.Children.Add(picker);
                continue;
            }
            TextBox Input(string value, string prefix)
            {
                var box = new TextBox { Header = header + prefix, Text = value,
                    PlaceholderText = column.CellType == "date" ? "yyyy-MM-dd" : "" };
                AttachHostKeyboardInputActivation(box);
                panel.Children.Add(box);
                return box;
            }
            var lower = Input(prior.Lower, prior.IsRange ? " ≥" : "");
            var upper = prior.IsRange ? Input(prior.Upper, " ≤") : null;
            inputs.Add(() => new(column, lower.Text.Trim(), upper?.Text.Trim() ?? ""));
        }
        var alert = TableAlert(panel);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var submit = TableButton(Tr("Search.Filter.Label"), Tr("Search.Filter.Label"));
        var reset = TableButton(Tr("Settings.HotkeyRecorder.Reset"), Tr("Settings.HotkeyRecorder.Reset"));
        buttons.Children.Add(submit);
        buttons.Children.Add(reset);
        panel.Children.Add(buttons);
        var flyout = TableFlyout(panel, anchor);
        reset.Click += (_, _) => { apply([]); flyout.Hide(); };
        submit.Click += (_, _) =>
        {
            var next = inputs.Select(read => read()).Where(f => f.Lower.Length > 0 || f.Upper.Length > 0).ToArray();
            if (next.FirstOrDefault(f => !f.Valid) is { } bad)
            {
                alert.Text = Tr("CustomWidget.Table.Invalid") + " · " +
                    CustomWidgetExpressionEvaluator.Interpolate(bad.Column.Header, ctx);
                return;
            }
            apply(next);
            flyout.Hide();
        };
        flyout.ShowAt(anchor);
    }

    private void ShowTableImport(FrameworkElement anchor, string name, IReadOnlyList<CustomWidgetTableColumnSpec> columns,
        CustomWidgetEvaluationContext ctx, SaveTableRows save)
    {
        var manifest = _viewModel.Manifest;
        var panel = new StackPanel { Spacing = 7 };
        var hint = TableText(Tr("CustomWidget.Table.Paste"), true);
        hint.TextWrapping = TextWrapping.Wrap;
        hint.MaxLines = 0;
        panel.Children.Add(hint);
        var mapped = columns.Select(c => c with { Header = CustomWidgetExpressionEvaluator.Interpolate(c.Header, ctx) }).ToArray();
        var input = new TextBox { AcceptsReturn = true, Height = 108, TextWrapping = TextWrapping.Wrap,
            PlaceholderText = string.Join(", ", mapped.Select(c => c.Header)) };
        AttachHostKeyboardInputActivation(input);
        panel.Children.Add(input);
        var status = TableAlert(panel);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(actions);
        var submit = TableButton(Tr("CustomWidget.Table.Preview"), Tr("CustomWidget.Table.Preview"));
        var open = TableButton(Tr("Common.Open"), Tr("Common.Open"));
        actions.Children.Add(open);
        actions.Children.Add(submit);
        var flyout = TableFlyout(panel, anchor);
        List<CustomWidgetRecord>? preview = null;
        input.TextChanged += (_, _) =>
        {
            preview = null;
            submit.Content = Tr("CustomWidget.Table.Preview");
            status.Text = "";
        };
        open.Click += (_, _) => FireAndForgetSafeUi(async () =>
        {
            var owner = _viewModel.OwnerWindowHandleResolver?.Invoke() ?? IntPtr.Zero;
            if (owner == IntPtr.Zero) return;
            string? path = await FileOpenPickerService.PickSingleFileAsync(owner, [".csv", ".tsv", ".json"],
                Microsoft.Windows.Storage.Pickers.PickerLocationId.Desktop);
            if (string.IsNullOrEmpty(path)) return;
            try
            {
                input.Text = await WidgetTableImport.ReadFileAsync(path);
                if (input.Text.Length == 0) status.Text = Tr("CustomWidget.Table.Invalid");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException)
            {
                status.Text = Tr("CustomWidget.Table.Invalid") + " · " + (ex is FormatException ? ex.Message : "UTF-8");
            }
        });
        submit.Click += (_, _) => FireAndForgetSafeUi(async () =>
        {
            if (!ReferenceEquals(_viewModel.Manifest, manifest)) return;
            if (preview is null)
            {
                try
                {
                    preview = WidgetTableImport.Parse(input.Text, mapped, _viewModel.TableCapacity(name));
                    status.Text = $"× {preview.Count}  " + string.Join(" · ", mapped.Select(c =>
                        c.Header + " " + preview[0].GetField(c.Field)));
                    submit.Content = Tr("CustomWidget.Settings.ImportPackageShort");
                }
                catch (Exception ex) when (ex is FormatException or JsonException)
                {
                    status.Text = Tr("CustomWidget.Table.Invalid") + " · " + (ex is FormatException ? ex.Message : "JSON");
                }
                return;
            }
            submit.IsEnabled = false;
            if (await save(preview, null)) flyout.Hide();
            else { status.Text = Tr("CustomWidget.Table.Conflict"); submit.IsEnabled = true; }
        });
        flyout.ShowAt(anchor);
    }
}
