using DeskBox.Models;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace DeskBox.Controls;

public sealed partial class DesktopOrganizationTaskView
{
    private void RenderSources(DesktopOrganizationPlan plan)
    {
        _updatingSources = true;
        try
        {
            var scope = Session.BasePlan ?? plan;
            PersonalDesktopSourceButton.IsChecked = !scope.IncludePersonalDesktop && plan.IncludePersonalDesktop
                ? null : scope.IncludePersonalDesktop;
            PublicDesktopSourceButton.IsChecked = !scope.IncludePublicDesktop && plan.IncludePublicDesktop
                ? null : scope.IncludePublicDesktop;
            PublicDesktopSourceButton.Visibility = plan.PublicDesktopUnavailable ||
                plan.SourceItems.Any(item => item.SourceScope == DesktopOrganizationSourceScope.Public)
                    ? Visibility.Visible : Visibility.Collapsed;
            PublicImpactText.Text = T("DesktopOrganization.Public.Impact");
            PersonalSourceText.Text = T("DesktopOrganization.Public.PersonalLabel") + " (" +
                Format("DesktopOrganization.Preview.ItemCount", plan.SourceItems.Count(item => item.SourceScope == DesktopOrganizationSourceScope.Personal)) + ")";
            PublicSourceText.Text = plan.PublicDesktopUnavailable
                ? T("DesktopOrganization.Public.Unavailable")
                : T("DesktopOrganization.Public.SharedLabel") + " (" +
                    Format("DesktopOrganization.Preview.ItemCount", plan.SourceItems.Count(item => item.SourceScope == DesktopOrganizationSourceScope.Public)) + ")";
            PublicDesktopSourceButton.IsEnabled = !plan.PublicDesktopUnavailable;
            PersonalDesktopPathText.Text = plan.DesktopPath;
            PublicDesktopPathText.Text = plan.PublicDesktopPath;
            ToolTipService.SetToolTip(PersonalDesktopPathText, plan.DesktopPath);
            ToolTipService.SetToolTip(PublicDesktopPathText, plan.PublicDesktopPath);
            ToolTipService.SetToolTip(PersonalDesktopSourceButton, plan.DesktopPath);
            ToolTipService.SetToolTip(PublicDesktopSourceButton,
                T("DesktopOrganization.Public.Impact") + "\n" + plan.PublicDesktopPath);
        }
        finally { _updatingSources = false; }
    }

    private void SourceSelection_Changed(object sender, RoutedEventArgs e)
    {
        if (sender is CheckBox source)
            ChangeSource(source == PublicDesktopSourceButton
                ? DesktopOrganizationSourceScope.Public : DesktopOrganizationSourceScope.Personal,
                source.IsChecked == true);
    }

    private void ChangeSource(DesktopOrganizationSourceScope scope, bool enabled)
    {
        if (_updatingSources || _isScanning || _isExecuting || _hasCompletedExecution || Session.BasePlan is null) return;
        try
        {
            _dragController.CancelActiveDrag();
            DesktopOrganizationPlan updatedScope = Coordinator.CreatePreviewPlanWithOptionalItems(
                Session.BasePlan,
                Array.Empty<string>(),
                scope == DesktopOrganizationSourceScope.Personal ? enabled : Session.BasePlan.IncludePersonalDesktop,
                scope == DesktopOrganizationSourceScope.Public ? enabled : Session.BasePlan.IncludePublicDesktop);
            Session.UpdateSourceScopes(updatedScope, scope);
            SelectionFeedbackInfo.IsOpen = false;
            RenderSessionPlan();
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopOrganization] Source selection failed: {ex}");
            if (Session.EffectivePlan is not null) RenderSources(Session.EffectivePlan);
            ResultInfo.Severity = InfoBarSeverity.Error;
            ResultInfo.Title = T("DesktopOrganization.Result.FailedTitle");
            ResultInfo.Message = T("DesktopOrganization.Result.FailedBody");
            ResultInfo.IsOpen = true;
        }
    }

    private string BuildSourceResult(IReadOnlyList<OrganizationHistoryItem> completedItems, DesktopOrganizationSourceScope scope)
    {
        string name = T(scope == DesktopOrganizationSourceScope.Public
            ? "DesktopOrganization.Public.SharedLabel" : "DesktopOrganization.Public.PersonalLabel");
        bool selected = scope == DesktopOrganizationSourceScope.Public
            ? _lastExecutionPlan?.IncludePublicDesktop == true : _lastExecutionPlan?.IncludePersonalDesktop == true;
        return selected
            ? Format("DesktopOrganization.Public.SourceResult", name,
                completedItems.Count(item => item.SourceScope == scope),
                _runtimeRetainedItems.Count(item => item.SourceScope == scope))
            : string.Empty;
    }

    private void UpdateRecoveryState()
    {
        _pendingRecovery = Coordinator.HasPendingRecovery;
        RecoveryInfo.IsOpen = _pendingRecovery.Value;
        if (RecoveryInfo.IsOpen) ExecuteButton.IsEnabled = false;
    }

    private async void RecoverButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isExecuting) return;
        _dragController.CancelActiveDrag();
        _isExecuting = true;
        RecoverButton.IsEnabled = false;
        RefreshButton.IsEnabled = false;
        SourceSelectionHost.IsEnabled = false;
        try
        {
            await Coordinator.RecoverPendingAsync(OwnerWindowHandle);
            await ScanAsync();
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopOrganization] Recovery failed: {ex}");
            UpdateRecoveryState();
        }
        finally
        {
            _isExecuting = false;
            RecoverButton.IsEnabled = true;
            RefreshButton.IsEnabled = true;
            SourceSelectionHost.IsEnabled = true;
            UpdateSummary();
        }
    }

    private async void RetryPublicButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isExecuting || _lastExecutionPlan is null) return;
        _dragController.CancelActiveDrag();
        var remaining = _runtimeRetainedItems.Where(item => item.Reason != DesktopOrganizationRetentionReason.SourceChanged)
            .Select(item => item.SourcePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        try
        {
            var plan = Coordinator.CreateRetryPlan(_lastExecutionPlan, remaining);
            if (plan.EligibleItemCount > 0) await RunPlanAsync(plan);
        }
        catch (Exception ex)
        {
            App.Log($"[DesktopOrganization] Retry plan unavailable: {ex}");
            ResultInfo.Severity = InfoBarSeverity.Error;
            ResultInfo.Title = T("DesktopOrganization.Result.FailedTitle");
            ResultInfo.Message = T("DesktopOrganization.Error.TargetUnavailable");
            ResultInfo.IsOpen = true;
        }
    }
}
