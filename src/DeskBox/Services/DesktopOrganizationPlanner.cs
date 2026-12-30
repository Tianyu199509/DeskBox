using DeskBox.Models;

namespace DeskBox.Services;

public sealed class DesktopOrganizationPlanner
{
    public const int MaxNewWidgetCount = 5;
    public const int MinimumRecommendedItemCount = 5;
    public const int MinimumStandaloneCategoryItemCount = 1;

    private static readonly System.Collections.Frozen.FrozenSet<string> ReservedDeviceNames =
        System.Collections.Frozen.FrozenSet.ToFrozenSet(
        [
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        ],
        StringComparer.OrdinalIgnoreCase);

    private readonly DesktopOrganizationRuleResolver _ruleResolver;

    public DesktopOrganizationPlanner(DesktopOrganizationRuleResolver ruleResolver)
    {
        _ruleResolver = ruleResolver;
    }

    public DesktopOrganizationPlan CreatePlan(
        DesktopOrganizationScanResult scan,
        string storageRootPath,
        IReadOnlyCollection<WidgetConfig> widgets,
        IReadOnlyCollection<DesktopOrganizationRule> rules,
        Func<string, string>? categoryDisplayNameResolver = null,
        bool includePersonalDesktop = true,
        bool includePublicDesktop = false,
        IReadOnlySet<string>? optedInSourcePaths = null)
    {
        string normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(storageRootPath));
        categoryDisplayNameResolver ??= categoryId => categoryId;
        IReadOnlyCollection<DesktopOrganizationRule> ruleList =
            rules as IReadOnlyCollection<DesktopOrganizationRule> ?? rules.ToList();
        var targets = new Dictionary<string, MutableTarget>(StringComparer.Ordinal);
        var pendingByCategory = new Dictionary<string, List<DesktopOrganizationFileSnapshot>>(StringComparer.Ordinal);
        bool enforceDesktopNonOverlap =
            !string.IsNullOrWhiteSpace(scan.DesktopPath) &&
            !FileService.PathsOverlap(normalizedRoot, scan.DesktopPath);
        // A single tray click or drop opts in that path only. Never expand
        // the scope of its siblings, including when the preview is refreshed.
        var selectedItems = scan.Items.Select(item =>
        {
            bool sourceSelected = item.SourceScope == DesktopOrganizationSourceScope.Public
                ? includePublicDesktop : includePersonalDesktop;
            // Preserve real exclusions: an unchecked source must never make a
            // system file, placeholder or reparse point look selectable.
            if (!item.IsEligible || sourceSelected || optedInSourcePaths?.Contains(item.SourcePath) == true)
                return item;
            return item with { ExclusionReason = DesktopOrganizationExclusionReason.SourceNotSelected };
        }).ToList();

        bool personalSelected = includePersonalDesktop || selectedItems.Any(item =>
            item.SourceScope == DesktopOrganizationSourceScope.Personal && item.IsEligible);
        bool publicSelected = includePublicDesktop || selectedItems.Any(item =>
            item.SourceScope == DesktopOrganizationSourceScope.Public && item.IsEligible);
        if (personalSelected && publicSelected)
        {
            DesktopOrganizationScanner.ApplyQuickBatchLimit(selectedItems, optedInSourcePaths);
        }

        void AddItemToExistingWidget(WidgetConfig existingWidget, DesktopOrganizationFileSnapshot snapshot)
        {
            if (!targets.TryGetValue(existingWidget.Id, out MutableTarget? existing))
            {
                existing = new MutableTarget(
                    existingWidget.Id,
                    snapshot.CategoryId,
                    existingWidget.Id,
                    existingWidget.Name,
                    Path.GetFullPath(existingWidget.MappedFolderPath!),
                    createsWidget: false);
                targets.Add(existingWidget.Id, existing);
            }

            existing.Items.Add(snapshot);
        }

        foreach (DesktopOrganizationFileSnapshot item in selectedItems.Where(item => item.IsEligible))
        {
            DesktopOrganizationRule? rule = _ruleResolver.Resolve(item, ruleList, widgets);
            WidgetConfig? widget = ResolveTargetWidget(rule, widgets);
            if (widget is not null)
            {
                AddItemToExistingWidget(widget, item);
                continue;
            }

            DesktopOrganizationRule? pausedRule = _ruleResolver.ResolvePaused(item, ruleList, widgets);
            WidgetConfig? pausedWidget = ResolveTargetWidget(pausedRule, widgets);
            if (pausedWidget is not null &&
                (!enforceDesktopNonOverlap || !OverlapsScanDesktops(pausedWidget.MappedFolderPath!, scan)))
            {
                AddItemToExistingWidget(pausedWidget, item);
                continue;
            }

            if (!pendingByCategory.TryGetValue(item.CategoryId, out var pending))
            {
                pending = [];
                pendingByCategory.Add(item.CategoryId, pending);
            }

            pending.Add(item);
        }

        RoutePendingCategoriesToExistingWidgets(
            pendingByCategory,
            normalizedRoot,
            scan,
            enforceDesktopNonOverlap,
            widgets,
            ruleList,
            categoryDisplayNameResolver,
            AddItemToExistingWidget);

        MergeSmallAndOverflowCategories(pendingByCategory);

        // If overflow merging populated the catch-all "Other" bucket when an
        // existing "Other" widget is already present, reuse that widget too
        // instead of creating "Other (2)".
        RoutePendingCategoriesToExistingWidgets(
            pendingByCategory,
            normalizedRoot,
            scan,
            enforceDesktopNonOverlap,
            widgets,
            ruleList,
            categoryDisplayNameResolver,
            AddItemToExistingWidget);

        var reservedDirectories = widgets
            .Where(widget => !string.IsNullOrWhiteSpace(widget.MappedFolderPath))
            .Select(widget => Path.TrimEndingDirectorySeparator(Path.GetFullPath(widget.MappedFolderPath!)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (string categoryId in DesktopOrganizationCategoryIds.DefaultOrder)
        {
            if (!pendingByCategory.TryGetValue(categoryId, out var items) || items.Count == 0)
            {
                continue;
            }

            string displayName = categoryDisplayNameResolver(categoryId);
            string directory = ResolveTargetDirectoryPath(
                Path.Combine(normalizedRoot, SanitizeFolderName(displayName)),
                reservedDirectories);
            var target = new MutableTarget(
                $"category:{categoryId}",
                categoryId,
                Guid.NewGuid().ToString("N"),
                displayName,
                directory,
                createsWidget: true);
            target.Items.AddRange(items);
            targets.Add(target.WidgetId, target);
        }

        return new DesktopOrganizationPlan
        {
            DesktopPath = scan.DesktopPath,
            PublicDesktopPath = scan.PublicDesktopPath,
            PublicDesktopUnavailable = scan.PublicDesktopUnavailable,
            IncludePersonalDesktop = personalSelected,
            IncludePublicDesktop = publicSelected,
            SourceItems = scan.Items.ToList(),
            StorageRootPath = normalizedRoot,
            Targets = targets.Values
                .Select(target => target.ToPlan())
                .ToList(),
            ExcludedItems = selectedItems.Where(item => !item.IsEligible).ToList()
        };
    }

    private static void MergeSmallAndOverflowCategories(
        IDictionary<string, List<DesktopOrganizationFileSnapshot>> categories)
    {
        foreach (string emptyKey in categories
                     .Where(pair => pair.Value.Count == 0)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            categories.Remove(emptyKey);
        }

        if (categories.Count <= MaxNewWidgetCount)
        {
            return;
        }

        var other = categories.TryGetValue(DesktopOrganizationCategoryIds.Other, out var existingOther)
            ? existingOther
            : [];
        categories[DesktopOrganizationCategoryIds.Other] = other;

        while (categories.Count(pair => pair.Value.Count > 0) > MaxNewWidgetCount)
        {
            var smallest = categories
                .Where(pair =>
                    pair.Key != DesktopOrganizationCategoryIds.Other &&
                    pair.Value.Count > 0)
                .OrderBy(pair => pair.Value.Count)
                .ThenByDescending(pair => GetCategoryOrder(pair.Key))
                .First();
            other.AddRange(smallest.Value);
            categories.Remove(smallest.Key);
        }

        if (other.Count == 0)
        {
            categories.Remove(DesktopOrganizationCategoryIds.Other);
        }
    }

    public static DesktopOrganizationPlan CreateRetryPlan(
        DesktopOrganizationPlan previous, IReadOnlySet<string> remainingPaths, IReadOnlyCollection<WidgetConfig> widgets)
    {
        return new DesktopOrganizationPlan
        {
            Id = previous.Id,
            DesktopPath = previous.DesktopPath,
            PublicDesktopPath = previous.PublicDesktopPath,
            IncludePersonalDesktop = previous.IncludePersonalDesktop,
            IncludePublicDesktop = previous.IncludePublicDesktop,
            StorageRootPath = previous.StorageRootPath,
            SourceItems = previous.SourceItems,
            ExcludedItems = previous.ExcludedItems,
            Targets = previous.Targets.Select(target =>
            {
                WidgetConfig? liveWidget = widgets.FirstOrDefault(widget =>
                    string.Equals(widget.Id, target.TargetWidgetId, StringComparison.Ordinal) &&
                    !widget.IsDisabled &&
                    widget.WidgetKind == WidgetKind.File &&
                    !string.IsNullOrWhiteSpace(widget.MappedFolderPath));
                return target.CloneWith(
                    target.TargetWidgetId,
                    liveWidget?.Name ?? target.SuggestedDisplayName,
                    liveWidget is not null ? Path.GetFullPath(liveWidget.MappedFolderPath!) : target.TargetDirectoryPath,
                    target.CreatesWidget && liveWidget is null,
                    target.Items.Where(item => remainingPaths.Contains(item.SourcePath)));
            })
                .Where(target => target.Items.Count > 0).ToList()
        };
    }

    private static int GetCategoryOrder(string categoryId)
    {
        for (int index = 0; index < DesktopOrganizationCategoryIds.DefaultOrder.Count; index++)
        {
            if (string.Equals(
                    DesktopOrganizationCategoryIds.DefaultOrder[index],
                    categoryId,
                    StringComparison.Ordinal))
            {
                return index;
            }
        }

        return int.MaxValue;
    }

    internal static string SanitizeFolderName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return DesktopOrganizationCategoryIds.Other;
        }

        char[] invalidChars = Path.GetInvalidFileNameChars();
        string cleaned = string.Concat(name.Trim().Select(character =>
            character == '/' || character == '\\' || char.IsControl(character) || invalidChars.Contains(character)
                ? '_'
                : character))
            .Trim()
            .TrimEnd('.', ' ');

        if (string.IsNullOrWhiteSpace(cleaned) || cleaned.All(ch => ch == '.'))
        {
            return DesktopOrganizationCategoryIds.Other;
        }

        const int maxLength = 80;
        if (cleaned.Length > maxLength)
        {
            cleaned = cleaned[..maxLength].TrimEnd('.', ' ');
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                return DesktopOrganizationCategoryIds.Other;
            }
        }

        int dotIndex = cleaned.IndexOf('.');
        string stem = (dotIndex >= 0 ? cleaned[..dotIndex] : cleaned).TrimEnd(' ');
        if (ReservedDeviceNames.Contains(stem))
        {
            cleaned = $"_{cleaned}";
        }

        return cleaned;
    }

    private static WidgetConfig? ResolveTargetWidget(
        DesktopOrganizationRule? rule,
        IReadOnlyCollection<WidgetConfig> widgets)
    {
        if (rule is null)
        {
            return null;
        }

        WidgetConfig? widget = widgets.FirstOrDefault(candidate =>
            string.Equals(candidate.Id, rule.TargetWidgetId, StringComparison.Ordinal));
        return widget is not null &&
               widget.WidgetKind == WidgetKind.File &&
               !widget.IsDisabled &&
               !string.IsNullOrWhiteSpace(widget.MappedFolderPath)
            ? widget
            : null;
    }

    private static bool OverlapsScanDesktops(string targetDirectoryPath, DesktopOrganizationScanResult scan)
    {
        if (!string.IsNullOrWhiteSpace(scan.DesktopPath) &&
            FileService.PathsOverlap(targetDirectoryPath, scan.DesktopPath))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(scan.PublicDesktopPath) &&
               FileService.PathsOverlap(targetDirectoryPath, scan.PublicDesktopPath);
    }

    private static void RoutePendingCategoriesToExistingWidgets(
        IDictionary<string, List<DesktopOrganizationFileSnapshot>> pendingByCategory,
        string normalizedRoot,
        DesktopOrganizationScanResult scan,
        bool enforceDesktopNonOverlap,
        IReadOnlyCollection<WidgetConfig> widgets,
        IReadOnlyCollection<DesktopOrganizationRule> rules,
        Func<string, string> categoryDisplayNameResolver,
        Action<WidgetConfig, DesktopOrganizationFileSnapshot> addItemToExistingWidget)
    {
        foreach (string categoryId in DesktopOrganizationCategoryIds.DefaultOrder)
        {
            if (!pendingByCategory.TryGetValue(categoryId, out List<DesktopOrganizationFileSnapshot>? items) ||
                items.Count == 0)
            {
                continue;
            }

            string displayName = categoryDisplayNameResolver(categoryId);
            string expectedDirectory = Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(Path.Combine(normalizedRoot, SanitizeFolderName(displayName))));
            WidgetConfig? existingWidget = FindImplicitCategoryWidget(
                displayName,
                expectedDirectory,
                normalizedRoot,
                scan,
                enforceDesktopNonOverlap,
                widgets,
                rules);
            if (existingWidget is null)
            {
                continue;
            }

            HashSet<string> excludedExtensions = rules
                .Where(rule => string.Equals(rule.TargetWidgetId, existingWidget.Id, StringComparison.Ordinal))
                .SelectMany(rule => rule.ExcludedExtensions)
                .Select(DesktopOrganizationClassifier.NormalizeExtension)
                .Where(ext => !string.IsNullOrEmpty(ext))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var remaining = new List<DesktopOrganizationFileSnapshot>();
            foreach (DesktopOrganizationFileSnapshot item in items)
            {
                if (excludedExtensions.Contains(item.Extension))
                {
                    remaining.Add(item);
                }
                else
                {
                    addItemToExistingWidget(existingWidget, item);
                }
            }

            if (remaining.Count == 0)
            {
                pendingByCategory.Remove(categoryId);
            }
            else
            {
                pendingByCategory[categoryId] = remaining;
            }
        }
    }

    private static WidgetConfig? FindImplicitCategoryWidget(
        string displayName,
        string expectedDirectory,
        string normalizedRoot,
        DesktopOrganizationScanResult scan,
        bool enforceDesktopNonOverlap,
        IReadOnlyCollection<WidgetConfig> widgets,
        IReadOnlyCollection<DesktopOrganizationRule> rules)
    {
        HashSet<string> widgetsWithPositiveRules = rules
            .Where(rule =>
                rule.CategoryIds.Count > 0 ||
                rule.SubtypeIds.Count > 0 ||
                rule.Extensions.Count > 0)
            .Select(rule => rule.TargetWidgetId)
            .ToHashSet(StringComparer.Ordinal);

        List<WidgetConfig> eligibleWidgets = widgets
            .Where(widget =>
                widget.WidgetKind == WidgetKind.File &&
                !widget.IsDisabled &&
                !string.IsNullOrWhiteSpace(widget.MappedFolderPath) &&
                !widgetsWithPositiveRules.Contains(widget.Id) &&
                !DragDrop.StoreVirtualizedPathPolicy.IsWriteBlockedDestination(widget.MappedFolderPath) &&
                (!enforceDesktopNonOverlap || !OverlapsScanDesktops(widget.MappedFolderPath!, scan)))
            .OrderBy(widget => widget.Id, StringComparer.Ordinal)
            .ToList();

        WidgetConfig? byExpectedDirectory = eligibleWidgets.FirstOrDefault(widget =>
            string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(widget.MappedFolderPath!)),
                expectedDirectory,
                StringComparison.OrdinalIgnoreCase));
        if (byExpectedDirectory is not null)
        {
            return byExpectedDirectory;
        }

        string trimmedDisplayName = displayName.Trim();
        if (trimmedDisplayName.Length == 0)
        {
            return null;
        }

        return eligibleWidgets
            .Where(widget =>
                FileService.IsPathUnderDirectory(widget.MappedFolderPath!, normalizedRoot) &&
                string.Equals(
                    widget.Name?.Trim(),
                    trimmedDisplayName,
                    StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(widget => widget.FollowsDefaultStoragePath)
            .ThenBy(widget => widget.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    internal static string ResolveTargetDirectoryPath(
        string desiredPath,
        ISet<string>? reservedDirectories = null)
    {
        string normalizedPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(desiredPath));
        if ((reservedDirectories is null || !reservedDirectories.Contains(normalizedPath)) &&
            CanReuseOrCreateTargetDirectory(normalizedPath))
        {
            reservedDirectories?.Add(normalizedPath);
            return normalizedPath;
        }

        string available = Path.TrimEndingDirectorySeparator(
            FileService.GetAvailablePath(normalizedPath, reservedDirectories));
        reservedDirectories?.Add(available);
        return available;
    }

    private static bool CanReuseOrCreateTargetDirectory(string normalizedPath)
    {
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(normalizedPath);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException or
            System.Security.SecurityException)
        {
            return false;
        }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            return false;
        }

        if ((attributes & (FileAttributes.Hidden |
                           FileAttributes.System |
                           FileAttributes.Temporary)) != 0)
        {
            return false;
        }

        return DeskBox.Platform.StorageMigrationNativeMethods.IsSafeTraversablePath(normalizedPath) &&
               !FileService.IsFileSystemLink(normalizedPath);
    }

    private sealed class MutableTarget(
        string sourceBucketId,
        string categoryId,
        string widgetId,
        string displayName,
        string directoryPath,
        bool createsWidget)
    {
        public string SourceBucketId { get; } = sourceBucketId;
        public string CategoryId { get; } = categoryId;
        public string WidgetId { get; } = widgetId;
        public string DisplayName { get; } = displayName;
        public string DirectoryPath { get; } = directoryPath;
        public bool CreatesWidget { get; } = createsWidget;
        public List<DesktopOrganizationFileSnapshot> Items { get; } = [];

        public DesktopOrganizationTargetPlan ToPlan() => new()
        {
            SourceBucketId = SourceBucketId,
            CategoryId = CategoryId,
            TargetWidgetId = WidgetId,
            SuggestedDisplayName = DisplayName,
            TargetDirectoryPath = DirectoryPath,
            CreatesWidget = CreatesWidget,
            Items = Items.ToList()
        };
    }
}
