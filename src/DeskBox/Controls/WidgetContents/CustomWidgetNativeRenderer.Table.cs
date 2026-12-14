using System.Globalization;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace DeskBox.Controls.WidgetContents;

public sealed partial class CustomWidgetNativeRenderer
{
    private sealed class TableRowSlot
    {
        public required Border Element;
        public required CustomWidgetEvaluationContext Context;
        public required string[] Values;
        public required string?[] Colors;
    }

    private FrameworkElement BuildTable(CustomWidgetNodeSpec spec, CustomWidgetEvaluationContext ctx)
    {
        IReadOnlyList<CustomWidgetTableColumnSpec> columns = spec.TableColumns;
        string name = CustomWidgetTableValidation.CollectionName(spec);
        bool writable = !_isNodeSelectionEnabled && CustomWidgetTableValidation.CanWrite(_viewModel.Manifest, name);
        bool edit = writable && columns.Any(c => c.Editable);
        string sortKey = $"__tableSort.{spec.Id ?? spec.NodePath}";
        string[] sort = (ctx.State.GetValueOrDefault(sortKey) ?? "").Split(':', 2);
        string field = sort[0];
        bool desc = sort.Length == 2 && sort[1] == "desc";
        int page = 0;
        int limit = spec.TablePageSize > 0 ? spec.TablePageSize : spec.MaxLines > 0 ? spec.MaxLines : 200;
        string query = "";
        IReadOnlyList<WidgetTableFilter> filters = [];
        int[] visible = [];
        double width = 0, height = 0;
        TextBlock? empty = null;
        string cultureName = "";
        string[] headers = [];
        string activeSort = "";
        bool details = false;
        var slots = new Dictionary<string, TableRowSlot>(StringComparer.Ordinal);
        var layout = new Grid();
        var tools = new Grid { ColumnSpacing = 4 };
        var header = new Grid();
        var rows = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = WrapInShadowHostGrid(rows),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        var footer = new StackPanel { Spacing = 4 };
        var totals = TableText("", true);
        totals.TextWrapping = TextWrapping.Wrap;
        totals.MaxLines = 0;
        totals.Margin = new Thickness(8, 4, 8, 2);
        var pager = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(2, 0, 2, 4) };
        var count = TableText("", true);
        var undoButton = TableButton("↶", Tr("Common.Undo"));
        undoButton.Visibility = Visibility.Collapsed;
        CustomWidgetViewModel.TableUndo? undo = null;
        var back = TableButton("‹", Tr("CustomWidget.Table.Previous"));
        var next = TableButton("›", Tr("CustomWidget.Table.Next"));
        back.Click += (_, _) => { page--; Refresh(ctx); scroll.ChangeView(null, 0, null); };
        next.Click += (_, _) => { page++; Refresh(ctx); scroll.ChangeView(null, 0, null); };
        pager.Children.Add(back);
        pager.Children.Add(count);
        pager.Children.Add(next);
        footer.Children.Add(totals);
        footer.Children.Add(pager);

        void AddPart(FrameworkElement part, bool stretch = false)
        {
            Grid.SetRow(part, layout.RowDefinitions.Count);
            layout.RowDefinitions.Add(new RowDefinition { Height = stretch ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            layout.Children.Add(part);
        }

        void Tool(FrameworkElement control, bool stretch = false)
        {
            Grid.SetColumn(control, tools.ColumnDefinitions.Count);
            tools.ColumnDefinitions.Add(new ColumnDefinition { Width = stretch ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            tools.Children.Add(control);
        }

        async Task<bool> Commit(IReadOnlyList<CustomWidgetRecord> batch, CustomWidgetRecord? original)
        {
            var change = await _viewModel.CommitTableAsync(name, batch, original);
            if (change is null) return false;
            undo = change;
            undoButton.Visibility = Visibility.Visible;
            return true;
        }
        undoButton.Click += (_, _) => FireAndForgetSafeUi(async () =>
        {
            if (undo is null) return;
            var result = await _viewModel.CommitTableAsync(name, [], undo: undo);
            if (result is null) ShowTableMessage(undoButton, Tr("CustomWidget.Table.Conflict"));
            undo = null;
            undoButton.Visibility = Visibility.Collapsed;
        });

        if (spec.TableSearchable)
        {
            var input = new TextBox { PlaceholderText = Tr("CustomWidget.Table.Search"), MinWidth = 40,
                FontSize = BodyFontSize, IsEnabled = !_isNodeSelectionEnabled };
            AttachHostKeyboardInputActivation(input);
            input.TextChanged += (_, _) => { query = input.Text.Trim(); page = 0; Refresh(ctx); };
            Tool(input, true);
            if (spec.TableColumns.Count > 0)
            {
                var filter = TableButton("", Tr("Search.Filter.Label"));
                var icon = new FontIcon { Glyph = "\uE71C", FontSize = 13 };
                filter.Content = icon;
                filter.Click += (_, _) => ShowTableFilters(filter, columns, filters, ctx, selected =>
                {
                    filters = selected;
                    filter.Content = selected.Count > 0 ? $"×{selected.Count}" : icon;
                    page = 0;
                    Refresh(ctx);
                    scroll.ChangeView(null, 0, null);
                });
                Tool(filter);
            }
        }
        if (writable && spec.TableAllowAdd && edit)
        {
            var add = TableButton("+", Tr("DesktopOrganization.Common.Add"));
            add.Click += (_, _) => ShowTableEditor(add, columns, ctx, null, Commit);
            Tool(add);
        }
        if (writable && spec.TableAllowImport)
        {
            var import = TableButton("⇩", Tr("CustomWidget.Settings.ImportPackageShort"));
            import.Click += (_, _) => ShowTableImport(import, name, columns, ctx, Commit);
            Tool(import);
        }
        if (edit || (writable && spec.TableAllowImport)) Tool(undoButton);
        if (tools.Children.Count > 0)
        {
            tools.Padding = new Thickness(6);
            AddPart(tools);
        }
        if (spec.ShowHeader) AddPart(header);
        AddPart(scroll, true);
        AddPart(footer);
        var outer = new Border
        {
            CornerRadius = CornerMedium, Background = ResolveCardBackground("default"),
            BorderBrush = DividerBrush, BorderThickness = new Thickness(1), Child = layout
        };

        Grid Line()
        {
            var grid = new Grid { ColumnSpacing = 8, Padding = new Thickness(8, 5, 8, 5) };
            foreach (int i in visible)
            {
                string size = columns[i].Width;
                GridLength track = ParseGridLength(string.IsNullOrWhiteSpace(size) ? "*" : size);
                // Independent Auto tracks in each row would misalign header and cells.
                if (track.IsAuto || (track.IsAbsolute && width > 0 && track.Value > width - 64))
                    track = new GridLength(1, GridUnitType.Star);
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = track });
            }
            if (details) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            return grid;
        }

        void RebuildHeader()
        {
            if (!spec.ShowHeader) return;
            var line = Line();
            for (int k = 0; k < visible.Length; k++)
            {
                int i = visible[k];
                var col = columns[i];
                string label = headers[i] + (col.Field == field ? (desc ? " ▾" : " ▴") : "");
                FrameworkElement title = TableText(label, true, col);
                if (spec.Sortable && !_isNodeSelectionEnabled)
                {
                    var button = TableButton(label, headers[i]);
                    button.Content = title;
                    button.Background = GetOrCreateSolidBrush(Microsoft.UI.Colors.Transparent);
                    button.BorderThickness = new Thickness(0);
                    button.HorizontalAlignment = HorizontalAlignment.Stretch;
                    button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    button.Click += (_, _) =>
                    {
                        bool same = field == col.Field;
                        field = same && desc ? "" : col.Field;
                        desc = same && !desc;
                        page = 0;
                        _viewModel.SetStateValueWithoutRebuild(sortKey, field.Length == 0 ? "" : field + (desc ? ":desc" : ":asc"));
                        Refresh(ctx);
                        scroll.ChangeView(null, 0, null);
                    };
                    title = button;
                }
                Grid.SetColumn(title, k);
                line.Children.Add(title);
            }
            header.Children.Clear();
            header.Children.Add(line);
        }

        TableRowSlot BuildRow(CustomWidgetEvaluationContext rowCtx, string[] values, string?[] colors,
            CustomWidgetRecord rec)
        {
            var line = Line();
            var box = new Border { Child = line, BorderBrush = DividerBrush, BorderThickness = new Thickness(0,1,0,0) };
            var slot = new TableRowSlot { Element = box, Context = rowCtx, Values = values, Colors = colors };
            for (int k = 0; k < visible.Length; k++)
            {
                int i = visible[k];
                var col = columns[i];
                var cell = TableCell(col, values[i], rowCtx, spec, edit && col.Editable, rec, Commit);
                Grid.SetColumn(cell, k);
                line.Children.Add(cell);
            }
            if (visible.Length < columns.Count)
            {
                var extra = TableText(string.Join("  ·  ", Enumerable.Range(0, columns.Count)
                    .Except(visible).Where(i => values[i].Length > 0).Select(i => headers[i] + " " + values[i])), true);
                if (extra.Text.Length > 0)
                {
                    line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    line.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    Grid.SetRow(extra, 1);
                    Grid.SetColumnSpan(extra, visible.Length);
                    line.Children.Add(extra);
                }
            }
            if (details)
            {
                var action = TableButton("···", Tr("CustomWidget.Table.Details"));
                Grid.SetColumn(action, visible.Length);
                action.Click += (_, _) => ShowTableEditor(action, columns, slot.Context, slot.Context.CurrentItem!, edit ? Commit : null);
                line.Children.Add(action);
            }
            if (spec.OnRowClick.Count > 0 && !_isNodeSelectionEnabled)
            {
                box.Tapped += (_, e) =>
                {
                    if (e.Handled) return;
                    e.Handled = true;
                    FireAndForgetSafeUi(() => _viewModel.ExecuteActionsAsync(spec.OnRowClick, slot.Context));
                };
            }
            return slot;
        }

        void Refresh(CustomWidgetEvaluationContext current)
        {
            ctx = current;
            var records = ResolveNodeCollectionRecords(spec, ctx, out _);
            var filtered = new List<(CustomWidgetRecord Record, int Index)>();
            for (int i = 0; i < records.Count; i++)
            {
                var rec = records[i];
                if (rec.IsDeleted || (!string.IsNullOrWhiteSpace(spec.Filter) &&
                    !CustomWidgetExpressionEvaluator.EvaluateCondition(spec.Filter, ctx.WithItem(rec, i)))) continue;
                if (columns.Count == 0)
                    columns = rec.Fields.Keys.Take(5).Select(key => new CustomWidgetTableColumnSpec(key, key)).ToArray();
                if (query.Length > 0 && !columns.Any(col => rec.GetField(col.Field).Contains(query, StringComparison.OrdinalIgnoreCase))) continue;
                if (filters.Count > 0 && !filters.All(f => f.Matches(rec))) continue;
                filtered.Add((rec, i));
            }
            var culture = TableCulture(ctx.CultureName);
            int[] plan = WidgetTableData.Visible(columns, width <= 0 ? 0 : Math.Max(1, width - 54));
            var titles = columns.Select(c => CustomWidgetExpressionEvaluator.Interpolate(c.Header, ctx)).ToArray();
            if (!plan.SequenceEqual(visible) || !titles.SequenceEqual(headers) || cultureName != culture.Name ||
                activeSort != field + desc)
            {
                if (!plan.SequenceEqual(visible) || !titles.SequenceEqual(headers) || cultureName != culture.Name)
                    slots.Clear();
                activeSort = field + desc;
                cultureName = culture.Name;
                visible = plan;
                headers = titles;
                details = !_isNodeSelectionEnabled && (edit || visible.Length < columns.Count);
                RebuildHeader();
            }

            var sortCol = columns.FirstOrDefault(c => c.Field == field);
            IEnumerable<(CustomWidgetRecord Record,int Index)> ordered = filtered;
            if (sortCol is not null)
            {
                var comparer = Comparer<string>.Create((x,y) => WidgetTableData.Compare(sortCol,x,y));
                ordered = desc ? filtered.OrderByDescending(x => x.Record.GetField(field), comparer)
                    : filtered.OrderBy(x => x.Record.GetField(field), comparer);
            }
            if (spec.TablePageSize > 0 && height > 0)
            {
                double chrome = (spec.ShowHeader ? 40 : 0) + (tools.Children.Count > 0 ? 46 : 0)
                    + (columns.Any(c => c.Aggregate is not null) ? 24 : 0);
                double rowHeight = Math.Max(40, BodyFontSize * 1.5 + 15)
                    + (details && visible.Length < columns.Count ? Math.Max(15, CaptionFontSize * 1.4) : 0);
                int fitted = (int)Math.Floor((height - chrome) / rowHeight);
                if (filtered.Count > Math.Min(fitted, spec.TablePageSize))
                    fitted = (int)Math.Floor((height - chrome - 36) / rowHeight);
                limit = Math.Clamp(fitted, 1, spec.TablePageSize);
            }
            page = Math.Clamp(page, 0, Math.Max(0, filtered.Count - 1) / limit);
            int start = page * limit;
            var nextSlots = new Dictionary<string,TableRowSlot>(StringComparer.Ordinal);
            int index = 0;
            foreach (var (rec, originalIndex) in ordered.Skip(start).Take(limit))
            {
                var row = ctx.WithItem(rec, originalIndex);
                string[] cells = columns.Select(c => !string.IsNullOrWhiteSpace(c.Format)
                    ? CustomWidgetExpressionEvaluator.Interpolate(c.Format, row)
                    : c.CellType == "status" ? TableChoiceLabel(c,rec.GetField(c.Field),row) : WidgetTableData.Display(c, rec.GetField(c.Field), culture)).ToArray();
                string?[] colors = columns.Select(c => c.Color is null ? null : CustomWidgetExpressionEvaluator.Interpolate(c.Color, row)).ToArray();
                string key = rec.Id;
                if (!slots.TryGetValue(key, out var slot) || nextSlots.ContainsKey(key) || !cells.SequenceEqual(slot.Values) ||
                    !colors.SequenceEqual(slot.Colors) || (edit && !ReferenceEquals(rec, slot.Context.CurrentItem)))
                    slot = BuildRow(row, cells, colors, rec);
                slot.Context = row;
                nextSlots.TryAdd(key, slot);
                slot.Element.Background = spec.Striped && index % 2 == 1 ? SubtleHoverBrush : GetOrCreateSolidBrush(Microsoft.UI.Colors.Transparent);
                if (index >= rows.Children.Count || rows.Children[index] != slot.Element)
                {
                    if (rows.Children.Contains(slot.Element)) rows.Children.Remove(slot.Element);
                    rows.Children.Insert(index, slot.Element);
                }
                index++;
            }
            slots = nextSlots;
            if (index == 0 && empty is not null && rows.Children.Count == 1 && rows.Children[0] == empty)
            {
                empty.Text = !string.IsNullOrWhiteSpace(spec.EmptyState?.Title)
                    ? CustomWidgetExpressionEvaluator.Interpolate(spec.EmptyState.Title, ctx)
                    : Tr("CustomWidget.Renderer.EmptyList", ctx.CultureName);
                return;
            }
            while (rows.Children.Count > index) rows.Children.RemoveAt(rows.Children.Count - 1);
            if (index == 0)
            {
                empty = TableText(!string.IsNullOrWhiteSpace(spec.EmptyState?.Title)
                    ? CustomWidgetExpressionEvaluator.Interpolate(spec.EmptyState.Title, ctx)
                    : Tr("CustomWidget.Renderer.EmptyList", ctx.CultureName), true);
                empty.Margin = new Thickness(8,12,8,12);
                empty.HorizontalAlignment = HorizontalAlignment.Center;
                rows.Children.Add(empty);
            }
            pager.Visibility = filtered.Count > limit ? Visibility.Visible : Visibility.Collapsed;
            back.IsEnabled = page > 0;
            next.IsEnabled = start + index < filtered.Count;
            count.Text = $"{start + 1}–{start + index} / {filtered.Count}";
            totals.Text = string.Join("   ·   ", columns.Select((col,i) => (col,i)).Where(x => x.col.Aggregate is not null)
                .Select(x =>
                {
                    string value=WidgetTableData.Aggregate(x.col,filtered.Select(r=>r.Record),culture);
                    if (spec.Id is { } tableId && _viewModel.PreviewRuntime is { } trial)
                        trial.VisibleTotals[(tableId,x.col.Field)]=(value,culture);
                    return headers[x.i]+" "+TableSummarySymbol(x.col.Aggregate)+" "+value;
                }));
            totals.Visibility = totals.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        Refresh(ctx);
        RegisterRetainedPatcher(Refresh);
        layout.SizeChanged += (_, e) =>
        {
            if (Math.Abs(width - e.NewSize.Width) < 1 && Math.Abs(height - e.NewSize.Height) < 1) return;
            width = e.NewSize.Width;
            height = e.NewSize.Height;
            Refresh(ctx);
        };
        return ApplyContainerVisualOverrides(outer, spec, ctx);
    }

    private static CultureInfo TableCulture(string? name)
    {
        try { return string.IsNullOrEmpty(name) ? CultureInfo.CurrentCulture : CultureInfo.GetCultureInfo(name); }
        catch (CultureNotFoundException) { return CultureInfo.CurrentCulture; }
    }

    private static string TableSummarySymbol(string? op) => op switch
    {
        "count" => "#", "avg" => "Ø", "min" => "↓", "max" => "↑", _ => "Σ"
    };
}
