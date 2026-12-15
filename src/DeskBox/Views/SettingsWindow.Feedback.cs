using DeskBox.Helpers;
using DeskBox.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace DeskBox.Views;

public sealed partial class SettingsWindow
{
    private const string FeedbackWallUrl = "https://deskbox.fun/feedback/";
    private const string FeedbackTempDirectoryName = "DeskBoxFeedback";

    private FeedbackService? _feedbackService;
    private bool _feedbackDialogShowing;

    private FeedbackService FeedbackService => _feedbackService ??= new FeedbackService(
        localeProvider: () => _localizationService.CurrentCultureName);

    private async void ShowFeedbackDialogButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsRoot.XamlRoot is null || _feedbackDialogShowing)
        {
            return;
        }

        _feedbackDialogShowing = true;
        try
        {
            await ShowFeedbackDialogAsync();
        }
        finally
        {
            _feedbackDialogShowing = false;
        }
    }

    private async Task ShowFeedbackDialogAsync()
    {
        string T(string key) => _localizationService.T(key);
        string F(string key, object arg) => _localizationService.Format(key, arg);

        var kind = DeskBoxFeedbackKind.Suggestion;
        bool diagnosticsTouched = false;

        var noticeText = new TextBlock
        {
            Text = T("Feedback.Dialog.AnonymousNotice"),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.8,
        };
        var noticeBorder = new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = TryThemeBrush("CardBackgroundFillColorSecondaryBrush"),
            BorderBrush = TryThemeBrush("CardStrokeColorDefaultBrush"),
            Child = noticeText,
        };

        var diagnosticsCheckBox = new CheckBox
        {
            Content = T("Feedback.Dialog.AttachDiagnostics"),
            IsChecked = false,
            // The dialog opens on the Suggestion kind, which never offers diagnostics.
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 10, 0, 0),
        };
        diagnosticsCheckBox.Click += (_, _) => diagnosticsTouched = true;

        var suggestionRadio = new RadioButton
        {
            GroupName = "FeedbackKind",
            Content = T("Feedback.Dialog.TypeSuggestion"),
            IsChecked = true,
        };
        var bugRadio = new RadioButton
        {
            GroupName = "FeedbackKind",
            Content = T("Feedback.Dialog.TypeBug"),
        };
        suggestionRadio.Checked += (_, _) =>
        {
            kind = DeskBoxFeedbackKind.Suggestion;
            // Diagnostics only apply to bug reports; hide the option entirely.
            diagnosticsCheckBox.Visibility = Visibility.Collapsed;
            diagnosticsCheckBox.IsChecked = false;
        };
        bugRadio.Checked += (_, _) =>
        {
            kind = DeskBoxFeedbackKind.Bug;
            diagnosticsCheckBox.Visibility = Visibility.Visible;
            if (!diagnosticsTouched) diagnosticsCheckBox.IsChecked = true;
        };

        var contentBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxLength = 2000,
            MinHeight = 120,
            PlaceholderText = T("Feedback.Dialog.ContentPlaceholder"),
            Margin = new Thickness(0, 12, 0, 0),
        };
        var counterText = new TextBlock
        {
            Text = _localizationService.Format("Feedback.Dialog.CharCount", 0),
            FontSize = 11,
            Opacity = 0.7,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 4, 0, 0),
        };
        var tooShortText = new TextBlock
        {
            Text = T("Feedback.Dialog.ContentTooShort"),
            FontSize = 11,
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 4, 12, 0),
        };
        var wallLink = new HyperlinkButton
        {
            Content = T("Feedback.Dialog.ViewWall"),
            NavigateUri = new Uri(FeedbackWallUrl),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 8, 0, 0),
            FontSize = 12,
        };

        var errorText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 10, 0, 0),
        };

        var formPanel = new StackPanel { Spacing = 0 };
        formPanel.Children.Add(noticeBorder);
        formPanel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 16,
            Margin = new Thickness(0, 12, 0, 0),
            Children = { suggestionRadio, bugRadio },
        });
        formPanel.Children.Add(contentBox);
        formPanel.Children.Add(new Grid { Children = { tooShortText, counterText } });
        formPanel.Children.Add(wallLink);
        // errorText intentionally lives OUTSIDE formPanel: once a submission
        // succeeds the form is collapsed, and a rate-limit or network error
        // surfaced afterwards would otherwise be invisible (feedback #115).

        var successIdText = new TextBlock
        {
            Text = string.Empty,
            FontSize = 26,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var successHint = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var successWallLink = new HyperlinkButton
        {
            Content = T("Feedback.Dialog.ViewWall"),
            NavigateUri = new Uri(FeedbackWallUrl),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 10, 0, 0),
        };
        var diagnosticsNote = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.75,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var resultPanel = new StackPanel { Visibility = Visibility.Collapsed };
        resultPanel.Children.Add(successIdText);
        resultPanel.Children.Add(successHint);
        resultPanel.Children.Add(successWallLink);
        resultPanel.Children.Add(diagnosticsNote);

        var submitAnotherButton = new Button
        {
            Content = T("Feedback.Dialog.SubmitAnother"),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0),
        };
        resultPanel.Children.Add(submitAnotherButton);

        var contentGrid = new Grid();
        contentGrid.Children.Add(formPanel);
        contentGrid.Children.Add(resultPanel);

        // Keep the attachment choice next to the submit action even when
        // the body needs to scroll (for example, at the minimum window height).
        var body = new ScrollViewer
        {
            Content = contentGrid,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var dialogContent = new Grid();
        dialogContent.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        dialogContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dialogContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(errorText, 1);
        Grid.SetRow(diagnosticsCheckBox, 2);
        dialogContent.Children.Add(body);
        dialogContent.Children.Add(errorText);
        dialogContent.Children.Add(diagnosticsCheckBox);

        var root = SettingsRoot.XamlRoot;
        void SizeFeedbackContent(XamlRoot sender, XamlRootChangedEventArgs? args) =>
            dialogContent.MaxHeight = Math.Max(100, sender.Size.Height - 200);
        SizeFeedbackContent(root, null);

        var dialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            Title = T("Feedback.Dialog.Title"),
            RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
            Content = dialogContent,
            PrimaryButtonText = T("Feedback.Dialog.Submit"),
            CloseButtonText = T("Common.Close"),
            DefaultButton = ContentDialogButton.Primary,
        };

        // Rate limiting outlives a single validation pass: editing the text
        // must not re-enable submit while the window is still open, yet the
        // dialog auto-unlocks via timer once the cooldown expires (FB#1270).
        bool rateLimitedPrimaryDisabled = false;
        DateTimeOffset? cooldownEndsAtUtc = null;
        Microsoft.UI.Dispatching.DispatcherQueueTimer? cooldownTimer = null;

        void StopCooldownTimer()
        {
            cooldownTimer?.Stop();
        }

        void RefreshValidation()
        {
            int length = contentBox.Text.Trim().Length;
            counterText.Text = _localizationService.Format("Feedback.Dialog.CharCount", length);
            tooShortText.Opacity = length is > 0 and < 10 ? 1 : 0;
            dialog.IsPrimaryButtonEnabled = !rateLimitedPrimaryDisabled && length is >= 10 and <= 2000;
        }

        void UpdateCooldownCountdown()
        {
            if (cooldownEndsAtUtc is not DateTimeOffset endsAt)
            {
                StopCooldownTimer();
                return;
            }

            int remainingMinutes = FeedbackCooldownPolicy.ComputeDisplayRemainingMinutes(
                DateTimeOffset.UtcNow,
                endsAt);
            if (remainingMinutes <= 0)
            {
                cooldownEndsAtUtc = null;
                rateLimitedPrimaryDisabled = false;
                errorText.Visibility = Visibility.Collapsed;
                StopCooldownTimer();
                RefreshValidation();
                return;
            }

            errorText.Text = F("Feedback.Dialog.RateLimited", remainingMinutes);
        }

        void StartCooldownTimer(TimeSpan waitDuration)
        {
            cooldownEndsAtUtc = DateTimeOffset.UtcNow + waitDuration;
            if (cooldownTimer is null)
            {
                Microsoft.UI.Dispatching.DispatcherQueue? queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
                if (queue is not null)
                {
                    cooldownTimer = queue.CreateTimer();
                    cooldownTimer.Interval = TimeSpan.FromSeconds(1);
                    cooldownTimer.IsRepeating = true;
                    cooldownTimer.Tick += (_, _) => UpdateCooldownCountdown();
                }
            }

            if (cooldownTimer is not null && !cooldownTimer.IsRunning)
            {
                cooldownTimer.Start();
            }
        }

        void RestoreFormControls()
        {
            dialog.PrimaryButtonText = T("Feedback.Dialog.Submit");
            suggestionRadio.IsEnabled = true;
            bugRadio.IsEnabled = true;
            contentBox.IsEnabled = true;
            diagnosticsCheckBox.IsEnabled = true;
            RefreshValidation();
        }

        void ShowSubmitError(string message, bool disablePrimary, TimeSpan? cooldownWait = null)
        {
            rateLimitedPrimaryDisabled = disablePrimary;
            errorText.Text = message;
            errorText.Visibility = Visibility.Visible;
            RestoreFormControls();
            if (disablePrimary)
            {
                // Retrying inside the rate-limit window can only fail again;
                // keep the button off while active, and start the countdown so
                // it re-enables automatically once the cooldown ends.
                dialog.IsPrimaryButtonEnabled = false;
                if (cooldownWait is TimeSpan wait && wait > TimeSpan.Zero)
                {
                    StartCooldownTimer(wait);
                }
            }
            else
            {
                cooldownEndsAtUtc = null;
                StopCooldownTimer();
            }
        }

        contentBox.TextChanged += (_, _) => RefreshValidation();

        submitAnotherButton.Click += (_, _) =>
        {
            cooldownEndsAtUtc = null;
            StopCooldownTimer();
            rateLimitedPrimaryDisabled = false;
            errorText.Visibility = Visibility.Collapsed;
            formPanel.Visibility = Visibility.Visible;
            body.ChangeView(null, 0, null, true);
            resultPanel.Visibility = Visibility.Collapsed;
            contentBox.Text = string.Empty;
            // Re-selecting Suggestion also resets the kind and hides the
            // diagnostics checkbox through its Checked handler.
            suggestionRadio.IsChecked = true;
            kind = DeskBoxFeedbackKind.Suggestion;
            // Success collapsed the primary button (empty text) and left the
            // inputs disabled — RestoreFormControls undoes both, otherwise
            // the "submit another" form comes back dead.
            RestoreFormControls();
            if (FeedbackService.TryGetRemainingCooldown() is TimeSpan remaining && remaining > TimeSpan.Zero)
            {
                int minutes = FeedbackCooldownPolicy.ComputeDisplayRemainingMinutes(
                    DateTimeOffset.UtcNow,
                    DateTimeOffset.UtcNow + remaining);
                ShowSubmitError(F("Feedback.Dialog.RateLimited", minutes), disablePrimary: true, cooldownWait: remaining);
            }
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            args.Cancel = true;
            ContentDialogButtonClickDeferral deferral = args.GetDeferral();
            try
            {
                dialog.IsPrimaryButtonEnabled = false;
                suggestionRadio.IsEnabled = false;
                bugRadio.IsEnabled = false;
                contentBox.IsEnabled = false;
                diagnosticsCheckBox.IsEnabled = false;
                dialog.PrimaryButtonText = T("Feedback.Dialog.Submitting");
                errorText.Visibility = Visibility.Collapsed;

                string originalText = contentBox.Text;
                bool attachDiagnostics = diagnosticsCheckBox.IsChecked == true;
                DeskBoxFeedbackSubmissionResult result = await FeedbackService.SubmitAsync(
                    kind,
                    originalText,
                    attachDiagnostics);

                if (result.Ok && result.Id is long feedbackId)
                {
                    bool diagnosticsUploaded = true;
                    if (attachDiagnostics)
                    {
                        dialog.PrimaryButtonText = T("Feedback.Dialog.UploadingDiagnostics");
                        diagnosticsUploaded = await TryUploadDiagnosticsAsync(feedbackId);
                    }

                    successIdText.Text = F("Feedback.Dialog.SuccessId", feedbackId);
                    successHint.Text = T("Feedback.Dialog.SuccessHint");
                    diagnosticsNote.Text = T("Feedback.Dialog.DiagnosticsFailed");
                    diagnosticsNote.Visibility = attachDiagnostics && !diagnosticsUploaded
                        ? Visibility.Visible
                        : Visibility.Collapsed;
                    formPanel.Visibility = Visibility.Collapsed;
                    diagnosticsCheckBox.Visibility = Visibility.Collapsed;
                    body.ChangeView(null, 0, null, true);
                    resultPanel.Visibility = Visibility.Visible;
                    // Empty button text collapses the primary button in ContentDialog.
                    dialog.PrimaryButtonText = string.Empty;
                }
                else if (result.RetryAfterMinutes is int minutes && minutes > 0)
                {
                    TimeSpan wait = FeedbackCooldownPolicy.ResolveRateLimitWait(
                        FeedbackService.TryGetRemainingCooldown(),
                        minutes);
                    int displayMinutes = FeedbackCooldownPolicy.ComputeDisplayRemainingMinutes(
                        DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow + wait);
                    ShowSubmitError(F("Feedback.Dialog.RateLimited", displayMinutes), disablePrimary: true, cooldownWait: wait);
                }
                else
                {
                    ShowSubmitError(T("Feedback.Dialog.NetworkError"), disablePrimary: false);
                }
            }
            catch (Exception ex)
            {
                // Last-resort guard: any unexpected failure must still land on
                // a visible error and complete the deferral, never leave the
                // dialog stuck on "Submitting…" (feedback #115).
                App.Log($"[Feedback] Submit handler failed unexpectedly: {ex}");
                ShowSubmitError(T("Feedback.Dialog.NetworkError"), disablePrimary: false);
            }
            finally
            {
                deferral.Complete();
            }
        };

        root.Changed += SizeFeedbackContent;
        try
        {
            await dialog.ShowAsync();
        }
        finally
        {
            root.Changed -= SizeFeedbackContent;
            StopCooldownTimer();
        }
    }

    private async Task<bool> TryUploadDiagnosticsAsync(long feedbackId)
    {
        string tempDirectory = Path.Combine(Path.GetTempPath(), FeedbackTempDirectoryName);
        try
        {
            return await _appActions.UploadDiagnosticsForFeedbackAsync(feedbackId, tempDirectory);
        }
        catch (Exception ex)
        {
            App.Log($"[Feedback] Diagnostics export for upload failed: {ex.Message}");
            return false;
        }
    }

    private async void ShowMyFeedbackButton_Click(object sender, RoutedEventArgs e)
    {
        if (SettingsRoot.XamlRoot is null || _feedbackDialogShowing)
        {
            return;
        }

        _feedbackDialogShowing = true;
        try
        {
            await ShowMyFeedbackDialogAsync();
        }
        finally
        {
            _feedbackDialogShowing = false;
        }
    }

    private async Task ShowMyFeedbackDialogAsync()
    {
        string T(string key) => _localizationService.T(key);

        var dialog = new ContentDialog
        {
            XamlRoot = SettingsRoot.XamlRoot,
            RequestedTheme = NeutralInteractionBrush.ResolveEffectiveElementTheme(SettingsRoot),
            Title = T("Feedback.My.Title"),
            SecondaryButtonText = T("Common.Refresh"),
            CloseButtonText = T("Common.Close"),
            MinWidth = 520,
        };

        using var dialogCts = new CancellationTokenSource();
        bool dialogClosed = false;
        int loadGeneration = 0;

        dialog.Closed += (_, _) =>
        {
            dialogClosed = true;
            try
            {
                dialogCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        };

        async Task LoadAsync()
        {
            if (dialogClosed)
            {
                return;
            }

            int generation = ++loadGeneration;
            dialog.IsSecondaryButtonEnabled = false;
            dialog.Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new ProgressRing
                    {
                        IsActive = true,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Width = 32,
                        Height = 32,
                    },
                },
            };

            DeskBoxFeedbackMineResult result;
            try
            {
                result = await FeedbackService.GetMyFeedbackAsync(dialogCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                App.Log($"[Feedback] Load my feedback failed unexpectedly: {ex}");
                result = DeskBoxFeedbackMineResult.Failure();
            }

            if (dialogClosed || generation != loadGeneration)
            {
                return;
            }

            dialog.IsSecondaryButtonEnabled = true;

            if (!result.Ok)
            {
                var retryButton = new Button { Content = T("Feedback.My.Retry") };
                retryButton.Click += (_, _) => _ = LoadAsync();
                dialog.Content = new StackPanel
                {
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = T("Feedback.My.LoadFailed"), TextWrapping = TextWrapping.Wrap },
                        retryButton,
                    },
                };
                return;
            }

            if (result.Items.Count == 0)
            {
                dialog.Content = new TextBlock
                {
                    Text = T("Feedback.My.Empty"),
                    TextWrapping = TextWrapping.Wrap,
                    Opacity = 0.8,
                };
                return;
            }

            var listPanel = new StackPanel { Spacing = 12, Padding = new Thickness(0, 0, 8, 0) };
            foreach (DeskBoxFeedbackItem item in result.Items)
            {
                listPanel.Children.Add(BuildMyFeedbackCard(item, dialogCts.Token, () => dialogClosed));
            }

            dialog.Content = new ScrollViewer
            {
                Content = listPanel,
                MaxHeight = 460,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            };
        }

        dialog.SecondaryButtonClick += (sender, args) =>
        {
            args.Cancel = true;
            _ = LoadAsync();
        };

        _ = LoadAsync();
        await dialog.ShowAsync();
    }

    private UIElement BuildMyFeedbackCard(
        DeskBoxFeedbackItem item,
        CancellationToken dialogToken,
        Func<bool> isDialogClosed)
    {
        string T(string key) => _localizationService.T(key);
        string F(string key, object arg) => _localizationService.Format(key, arg);

        string typeLabel = item.Type == "bug" ? T("Feedback.Dialog.TypeBug") : T("Feedback.Dialog.TypeSuggestion");
        var metaText = new TextBlock
        {
            Text = $"#{item.Id} · {typeLabel} · {StatusText(item.Status)} · {item.CreatedAt.ToLocalTime():d}"
                + (string.IsNullOrEmpty(item.AppVersion) ? string.Empty : $" · v{item.AppVersion}"),
            FontSize = 11.5,
            Opacity = 0.75,
            TextWrapping = TextWrapping.Wrap,
        };
        var contentText = new TextBlock
        {
            Text = item.Content,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 6, 0, 0),
        };

        var card = new StackPanel { Spacing = 0 };
        card.Children.Add(metaText);
        card.Children.Add(contentText);

        var messagesPanel = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 10, 0, 0),
        };

        if (item.Messages is { Count: > 0 })
        {
            foreach (DeskBoxFeedbackMessage message in item.Messages)
            {
                messagesPanel.Children.Add(BuildFeedbackMessageBubble(message));
            }
        }
        else if (!string.IsNullOrEmpty(item.Reply))
        {
            messagesPanel.Children.Add(BuildFeedbackMessageBubble(
                new DeskBoxFeedbackMessage(0, "official", null, item.Reply, item.CreatedAt),
                showTimestamp: false));
        }

        messagesPanel.Visibility = messagesPanel.Children.Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        card.Children.Add(messagesPanel);

        var addReplyButton = new Button
        {
            Content = T("Feedback.My.AddReply"),
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 10, 0, 0),
        };

        var replyBox = new TextBox
        {
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxLength = 2000,
            MinHeight = 68,
            MaxHeight = 140,
            PlaceholderText = T("Feedback.My.ReplyPlaceholder"),
        };
        ScrollViewer.SetVerticalScrollBarVisibility(replyBox, ScrollBarVisibility.Auto);

        var replyErrorText = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Opacity = 0.9,
            Visibility = Visibility.Collapsed,
        };

        var cancelReplyButton = new Button
        {
            Content = T("Common.Cancel"),
            FontSize = 12,
            Padding = new Thickness(10, 4, 10, 5),
        };

        var sendReplyButton = new Button
        {
            Content = T("Feedback.My.SendReply"),
            FontSize = 12,
            Padding = new Thickness(12, 4, 12, 5),
            IsEnabled = false,
        };
        if (Application.Current?.Resources.TryGetValue("AccentButtonStyle", out object accentStyle) == true &&
            accentStyle is Style buttonStyle)
        {
            sendReplyButton.Style = buttonStyle;
        }

        var composerPanel = new StackPanel
        {
            Spacing = 6,
            Margin = new Thickness(0, 10, 0, 0),
            Visibility = Visibility.Collapsed,
        };
        composerPanel.Children.Add(replyBox);
        composerPanel.Children.Add(replyErrorText);
        composerPanel.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelReplyButton, sendReplyButton },
        });

        bool sendingReply = false;
        void RefreshReplyButtonState()
        {
            int length = replyBox.Text.Trim().Length;
            sendReplyButton.IsEnabled = !sendingReply && length is >= 2 and <= 2000;
        }

        replyBox.TextChanged += (_, _) =>
        {
            if (replyErrorText.Visibility == Visibility.Visible)
            {
                replyErrorText.Visibility = Visibility.Collapsed;
            }

            RefreshReplyButtonState();
        };

        addReplyButton.Click += (_, _) =>
        {
            addReplyButton.Visibility = Visibility.Collapsed;
            composerPanel.Visibility = Visibility.Visible;
            replyBox.Focus(FocusState.Programmatic);
        };

        cancelReplyButton.Click += (_, _) =>
        {
            replyErrorText.Visibility = Visibility.Collapsed;
            composerPanel.Visibility = Visibility.Collapsed;
            addReplyButton.Visibility = Visibility.Visible;
        };

        sendReplyButton.Click += async (_, _) =>
        {
            if (sendingReply || isDialogClosed())
            {
                return;
            }

            sendingReply = true;
            replyBox.IsEnabled = false;
            cancelReplyButton.IsEnabled = false;
            sendReplyButton.IsEnabled = false;
            replyErrorText.Visibility = Visibility.Collapsed;

            try
            {
                DeskBoxFeedbackReplyResult replyResult = await FeedbackService.PostReplyAsync(
                    item.Id,
                    replyBox.Text,
                    dialogToken);
                if (isDialogClosed())
                {
                    return;
                }

                if (replyResult.Ok && replyResult.Message is { } createdMessage)
                {
                    messagesPanel.Children.Add(BuildFeedbackMessageBubble(createdMessage));
                    messagesPanel.Visibility = Visibility.Visible;
                    replyBox.Text = string.Empty;
                    composerPanel.Visibility = Visibility.Collapsed;
                    addReplyButton.Visibility = Visibility.Visible;
                }
                else if (replyResult.RetryAfterMinutes is int minutes && minutes > 0)
                {
                    replyErrorText.Text = F("Feedback.My.ReplyRateLimited", minutes);
                    replyErrorText.Visibility = Visibility.Visible;
                }
                else if (string.Equals(replyResult.Error, "content_too_short", StringComparison.Ordinal))
                {
                    replyErrorText.Text = T("Feedback.My.ReplyTooShort");
                    replyErrorText.Visibility = Visibility.Visible;
                }
                else
                {
                    replyErrorText.Text = T("Feedback.Dialog.NetworkError");
                    replyErrorText.Visibility = Visibility.Visible;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                App.Log($"[Feedback] Reply submit failed unexpectedly: {ex}");
                if (!isDialogClosed())
                {
                    replyErrorText.Text = T("Feedback.Dialog.NetworkError");
                    replyErrorText.Visibility = Visibility.Visible;
                }
            }
            finally
            {
                sendingReply = false;
                if (!isDialogClosed())
                {
                    replyBox.IsEnabled = true;
                    cancelReplyButton.IsEnabled = true;
                    RefreshReplyButtonState();
                }
            }
        };

        card.Children.Add(addReplyButton);
        card.Children.Add(composerPanel);

        return new Border
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = TryThemeBrush("CardBackgroundFillColorDefaultBrush")
                ?? TryThemeBrush("CardBackgroundFillColorSecondaryBrush"),
            BorderBrush = TryThemeBrush("CardStrokeColorDefaultBrush"),
            Child = card,
        };
    }

    private Border BuildFeedbackMessageBubble(DeskBoxFeedbackMessage message, bool showTimestamp = true)
    {
        string T(string key) => _localizationService.T(key);

        bool isOfficial = string.Equals(message.AuthorRole, "official", StringComparison.OrdinalIgnoreCase);
        bool isOp = string.Equals(message.AuthorRole, "op", StringComparison.OrdinalIgnoreCase);
        string authorLabel = isOfficial
            ? T("Feedback.My.ReplyLabel")
            : isOp
                ? T("Feedback.My.MyReplyLabel")
                : !string.IsNullOrWhiteSpace(message.AuthorNickname)
                    ? message.AuthorNickname!
                    : T("Feedback.My.CommunityReplyLabel");

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var roleText = new TextBlock
        {
            Text = authorLabel,
            FontSize = 11,
            FontWeight = Microsoft.UI.Text.FontWeights.Bold,
            TextWrapping = TextWrapping.NoWrap,
        };
        if (isOfficial)
        {
            roleText.Foreground = TryAccentBrush();
        }
        else
        {
            roleText.Opacity = 0.85;
        }

        headerGrid.Children.Add(roleText);

        if (showTimestamp && message.CreatedAt.Year > 2000)
        {
            var timeText = new TextBlock
            {
                Text = message.CreatedAt.ToLocalTime().ToString("g"),
                FontSize = 10.5,
                Opacity = 0.6,
                Margin = new Thickness(8, 0, 0, 0),
            };
            Grid.SetColumn(timeText, 1);
            headerGrid.Children.Add(timeText);
        }

        var bodyText = new TextBlock
        {
            Text = message.Content,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Margin = new Thickness(0, 3, 0, 0),
        };

        var bubbleStack = new StackPanel();
        bubbleStack.Children.Add(headerGrid);
        bubbleStack.Children.Add(bodyText);

        return new Border
        {
            Padding = new Thickness(10, 8, 10, 8),
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Background = TryThemeBrush("CardBackgroundFillColorSecondaryBrush"),
            BorderBrush = TryThemeBrush("CardStrokeColorDefaultBrush"),
            Child = bubbleStack,
        };
    }

    private string StatusText(string status)
    {
        return status switch
        {
            "open" => _localizationService.T("Feedback.Status.Open"),
            "confirmed" => _localizationService.T("Feedback.Status.Confirmed"),
            "in_progress" => _localizationService.T("Feedback.Status.InProgress"),
            "done" => _localizationService.T("Feedback.Status.Done"),
            "wontfix" => _localizationService.T("Feedback.Status.Wontfix"),
            _ => status,
        };
    }

    private Brush? TryAccentBrush() =>
        NeutralInteractionBrush.ResolveThemedResource("AccentTextFillColorPrimaryBrush", SettingsRoot);

    // Same lookups as the nested snapshot rows in SettingsWindow.xaml: the
    // notice/reply borders were declared with thickness+radius but no brushes,
    // so they never actually rendered a box.
    private Brush? TryThemeBrush(string key) =>
        NeutralInteractionBrush.ResolveThemedResource(key, SettingsRoot);
}
