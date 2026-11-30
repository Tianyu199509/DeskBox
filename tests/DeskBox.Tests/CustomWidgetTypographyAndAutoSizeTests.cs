using System.Text.Json.Nodes;
using DeskBox.Controls.WidgetContents;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.ViewModels;
using Xunit;

namespace DeskBox.Tests;

public sealed class CustomWidgetTypographyAndAutoSizeTests
{
    [Fact]
    public async Task ExplicitFontSize_RendersContinuousSizesWithoutTierQuantization_AndEvaluatesDynamicBindings()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "DeskBox_FontSizeCont_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const string manifestJson = """
            {
              "schemaVersion": 1,
              "id": "custom.ebook-reader",
              "name": "Reader",
              "settings": [
                { "key": "readerFontSize", "type": "number", "label": "Font Size", "default": "17" }
              ],
              "state": {
                "fontSize": 14,
                "lineScale": 1.6
              },
              "root": "main",
              "elements": {
                "main": {
                  "type": "Stack",
                  "children": ["chapter_body", "setting_bound_body", "rich_quote"]
                },
                "chapter_body": {
                  "type": "Text",
                  "text": "The quick brown fox jumps over the lazy dog.",
                  "fontSize": "${state.fontSize}",
                  "lineHeight": "${state.lineScale}"
                },
                "setting_bound_body": {
                  "type": "Markdown",
                  "text": "Chapter notes",
                  "fontSize": "${$settings.readerFontSize}"
                },
                "rich_quote": {
                  "type": "RichText",
                  "lineHeight": 26,
                  "spans": [
                    { "text": "Quote", "fontSize": "${state.fontSize + 2}" },
                    { "text": "Author", "fontSize": 13.5 }
                  ]
                }
              }
            }
            """;

            CustomWidgetParseResult validated = CustomWidgetManifestParser.ValidateWithRuntimeHints(manifestJson);
            Assert.True(validated.IsValid, string.Join(" | ", validated.Diagnostics.Select(d => d.Message)));
            Assert.DoesNotContain(
                validated.Diagnostics,
                d => d.Message.Contains("readerFontSize", StringComparison.Ordinal) &&
                     d.Message.Contains("never referenced", StringComparison.OrdinalIgnoreCase));

            var settingsService = new SettingsService(Path.Combine(tempDir, "settings.json"));
            var locService = new LocalizationService(settingsService);
            var store = new CustomWidgetDataStore("custom_ebook_reader", Path.Combine(tempDir, "widgets"));
            await store.WriteWorkspaceBundleAsync(manifestJson, logicJs: null, locales: null);

            using var vm = new CustomWidgetViewModel(
                new WidgetConfig { Id = "custom_ebook_reader", Name = "Reader", WidgetKind = WidgetKind.Custom },
                locService,
                store: store,
                dispatcherQueue: null,
                settingsService: settingsService);
            await vm.InitializeAsync();

            var profile = CustomWidgetHostAppearanceProfile.FromSettings(new AppSettings());
            var renderer = new CustomWidgetNativeRenderer(vm, appearanceProvider: () => profile);

            // Every integer size 12..30 must stay distinct with zero bucket quantization.
            for (int size = 12; size <= 30; size++)
            {
                var staticSpec = new CustomWidgetNodeSpec { Type = "Text", FontSize = size, FontSizeExpression = size.ToString() };
                Assert.True(renderer.TryResolveExplicitFontSize(staticSpec, vm.CreateEvaluationContext(), out double resolved));
                Assert.Equal((double)size, resolved);
            }

            CustomWidgetNodeSpec chapterSpec = vm.Manifest.View.Children[0];
            CustomWidgetNodeSpec markdownSpec = vm.Manifest.View.Children[1];
            CustomWidgetNodeSpec richSpec = vm.Manifest.View.Children[2];

            // Dynamic state-bound fontSize updates continuously step by step (14 -> 15 -> 16 -> 23 -> 24).
            foreach (int liveSize in new[] { 14, 15, 16, 19, 23, 24 })
            {
                await vm.ExecuteActionsAsync([new CustomWidgetActionSpec("state.set", Key: "fontSize", Value: liveSize.ToString())]);
                CustomWidgetEvaluationContext ctx = vm.CreateEvaluationContext();

                Assert.True(renderer.TryResolveExplicitFontSize(chapterSpec, ctx, out double chapterFs));
                Assert.Equal(liveSize, chapterFs);

                Assert.True(CustomWidgetNativeRenderer.TryResolveExplicitLineHeightPx(chapterSpec, chapterFs, ctx, out double chapterLh));
                Assert.Equal(liveSize * 1.6, chapterLh, precision: 3);

                Assert.True(CustomWidgetNativeRenderer.TryResolveExplicitSpanFontSize(richSpec.Spans[0], ctx, out double span0Fs));
                Assert.Equal(liveSize + 2, span0Fs);

                Assert.True(CustomWidgetNativeRenderer.TryResolveExplicitSpanFontSize(richSpec.Spans[1], ctx, out double span1Fs));
                Assert.Equal(13.5, span1Fs);

                Assert.True(CustomWidgetNativeRenderer.TryResolveExplicitLineHeightPx(richSpec, 14, ctx, out double explicitPxLh));
                Assert.Equal(26.0, explicitPxLh);
            }

            // Settings-bound fontSize also resolves accurately.
            Assert.True(renderer.TryResolveExplicitFontSize(markdownSpec, vm.CreateEvaluationContext(), out double mdFsBefore));
            Assert.Equal(17.0, mdFsBefore);

            await vm.SetSettingValueAsync("readerFontSize", "21");
            Assert.True(renderer.TryResolveExplicitFontSize(markdownSpec, vm.CreateEvaluationContext(), out double mdFsAfter));
            Assert.Equal(21.0, mdFsAfter);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void AutoSizeManifestParsing_AndStudioWorkspaceNormalization_HandleStringBooleanObjectAndAliases()
    {
        const string stringModeJson = """
        {
          "schemaVersion": 1,
          "id": "custom.daily-quote",
          "name": "Daily Quote",
          "autoSize": "height",
          "defaultSize": { "width": 320, "height": 260 },
          "root": "main",
          "elements": {
            "main": { "type": "Stack", "children": ["quote"] },
            "quote": { "type": "Text", "text": "Hello" }
          }
        }
        """;
        CustomWidgetManifest parsedString = CustomWidgetManifestParser.Parse(stringModeJson).Manifest!;
        Assert.True(parsedString.AutoSize.IsHeightAuto);
        Assert.Null(parsedString.AutoSize.MinHeight);
        Assert.Null(parsedString.AutoSize.MaxHeight);

        const string objectModeJson = """
        {
          "schemaVersion": 1,
          "id": "custom.daily-quote-bounded",
          "name": "Daily Quote Bounded",
          "autoSize": { "mode": "height", "minHeight": 120, "maxHeight": 620 },
          "root": "main",
          "elements": {
            "main": { "type": "Stack", "children": ["quote"] },
            "quote": { "type": "Text", "text": "Hello" }
          }
        }
        """;
        CustomWidgetManifest parsedObj = CustomWidgetManifestParser.Parse(objectModeJson).Manifest!;
        Assert.True(parsedObj.AutoSize.IsHeightAuto);
        Assert.Equal(120, parsedObj.AutoSize.MinHeight);
        Assert.Equal(620, parsedObj.AutoSize.MaxHeight);

        const string aliasJson = """
        {
          "schemaVersion": 1,
          "id": "custom.alias-fit",
          "name": "Alias Fit",
          "fitToContent": true,
          "root": "main",
          "elements": {
            "main": { "type": "Stack", "children": ["quote"] },
            "quote": { "type": "Text", "text": "Hello" }
          }
        }
        """;
        var engine = new StudioWorkspaceEngine();
        Assert.True(engine.SetFullBundle(aliasJson).Succeeded);
        engine.NormalizeDomInPlace();
        string normalized = engine.GetManifestJson()!;
        Assert.DoesNotContain("\"fitToContent\"", normalized, StringComparison.Ordinal);
        Assert.Contains("\"autoSize\": \"height\"", normalized, StringComparison.Ordinal);

        StudioWorkspaceOpResult editRes = engine.ApplyFlatManifestEdit(new StudioFlatManifestEditRequest(
            PatchRoot: new JsonObject
            {
                ["autoSize"] = new JsonObject
                {
                    ["mode"] = "height",
                    ["maxHeight"] = 540
                }
            }));
        Assert.True(editRes.Succeeded);
        CustomWidgetManifest afterEdit = CustomWidgetManifestParser.Parse(engine.GetManifestJson()!).Manifest!;
        Assert.True(afterEdit.AutoSize.IsHeightAuto);
        Assert.Equal(540, afterEdit.AutoSize.MaxHeight);
    }

    [Fact]
    public async Task WindowResizeAction_AndQuickJsCtxUiResize_DispatchRequestsAndManageAutoSizePauseState()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "DeskBox_WinResize_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const string manifestJson = """
            {
              "schemaVersion": 1,
              "id": "custom.adaptive-calendar",
              "name": "Adaptive Calendar",
              "autoSize": "height",
              "defaultSize": { "width": 320, "height": 280 },
              "script": { "entry": "logic.js", "tickIntervalMs": 0 },
              "state": {
                "targetWidth": 360,
                "observedWidth": 0,
                "observedHeight": 0
              },
              "root": "main",
              "elements": {
                "main": {
                  "type": "Stack",
                  "children": ["quote_text", "fit_btn", "script_btn"]
                },
                "quote_text": { "type": "Text", "text": "Dynamic quote" },
                "fit_btn": {
                  "type": "Button",
                  "text": "Fit",
                  "onClick": { "type": "window.resize", "fit": "height" }
                },
                "script_btn": {
                  "type": "Button",
                  "text": "Expand",
                  "onClick": { "type": "script.run", "fn": "expandAndFit" }
                }
              }
            }
            """;

            const string logicJs = """
            export function onInit(ctx) {
              ctx.state.observedWidth = ctx.env.windowWidth || 0;
              ctx.state.observedHeight = ctx.env.windowHeight || 0;
            }

            export function expandAndFit(ctx) {
              const baseW = ctx.env.windowWidth || 320;
              ctx.ui.resize({ width: baseW + 40, fit: 'height' });
            }
            """;

            CustomWidgetWorkspaceValidationResult validation = CustomWidgetScriptValidator.ValidateWorkspaceBundle(
                manifestJson,
                logicJs,
                strictAuthoring: true);
            Assert.True(validation.IsValid, string.Join(" | ", validation.Diagnostics.Select(d => d.Message)));

            // Empty window.resize in ctx.dispatch is caught by schema validator
            var schemaDiags = new List<CustomWidgetValidationDiagnostic>();
            CustomWidgetActionSchemaValidator.ValidateRawDispatchedActionsJson(
                "[{\"type\":\"window.resize\"}]",
                "badHandler",
                validation.Manifest!,
                new HashSet<string>(StringComparer.Ordinal),
                schemaDiags);
            Assert.Contains(schemaDiags, d => d.Code == "ScriptDispatchMissingResizeTarget");

            var settingsService = new SettingsService(Path.Combine(tempDir, "settings.json"));
            var locService = new LocalizationService(settingsService);
            var store = new CustomWidgetDataStore("custom_adaptive_calendar", Path.Combine(tempDir, "widgets"));
            await store.WriteWorkspaceBundleAsync(manifestJson, logicJs, locales: null);

            var config = new WidgetConfig
            {
                Id = "custom_adaptive_calendar",
                Name = "Adaptive Calendar",
                WidgetKind = WidgetKind.Custom,
                Width = 340,
                Height = 300
            };
            using var vm = new CustomWidgetViewModel(
                config,
                locService,
                store: store,
                dispatcherQueue: null,
                settingsService: settingsService);

            var capturedRequests = new List<CustomWidgetWindowResizeRequest>();
            vm.WindowResizeRequested += req => capturedRequests.Add(req);

            await vm.InitializeAsync();
            Assert.Equal("340", vm.State["observedWidth"]);
            Assert.Equal("300", vm.State["observedHeight"]);

            // Simulate user vertical manual resize pausing autoSize
            vm.SetAutoSizeHeightPaused(true, persist: false);
            Assert.True(vm.IsAutoSizeHeightPaused);
            Assert.Equal("恢复内容自适应高度", CustomWidgetContextMenuBuilder.ResolveFitHeightToContentMenuText("zh-CN", isPaused: true));
            Assert.Equal("Resume Auto-Fit Height", CustomWidgetContextMenuBuilder.ResolveFitHeightToContentMenuText("en-US", isPaused: true));

            // Executing script handler expandAndFit dispatches window.resize with width=380, fit=height, and clears pause!
            await vm.ExecuteActionsAsync([new CustomWidgetActionSpec("script.run", Fn: "expandAndFit")]);
            Assert.False(vm.IsAutoSizeHeightPaused);
            CustomWidgetWindowResizeRequest lastReq = Assert.Single(capturedRequests);
            Assert.Equal(380.0, lastReq.WidthDip);
            Assert.Null(lastReq.HeightDip);
            Assert.True(lastReq.FitHeightToContent);
            Assert.True(lastReq.ClearAutoSizePause);

            // Explicit numeric width/height action
            capturedRequests.Clear();
            await vm.ExecuteActionsAsync([new CustomWidgetActionSpec("window.resize", Width: "${state.targetWidth}", Height: "480")]);
            CustomWidgetWindowResizeRequest explicitReq = Assert.Single(capturedRequests);
            Assert.Equal(360.0, explicitReq.WidthDip);
            Assert.Equal(480.0, explicitReq.HeightDip);
            Assert.False(explicitReq.FitHeightToContent);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void PuaIconGlyphDetection_AppendsSegoeIconFallbacksWithoutDuplication()
    {
        Assert.False(CustomWidgetNativeRenderer.ContainsSegoeIconGlyph("CPU 42%"));
        Assert.False(CustomWidgetNativeRenderer.ContainsSegoeIconGlyph(string.Empty));
        Assert.True(CustomWidgetNativeRenderer.ContainsSegoeIconGlyph("\uE706"));
        Assert.True(CustomWidgetNativeRenderer.ContainsSegoeIconGlyph("\uE8B7 12:30"));

        Assert.Equal(
            "Cascadia Mono, Consolas",
            CustomWidgetNativeRenderer.ResolveIconAwareFontFamilySource("Cascadia Mono, Consolas", "12:30"));

        string emptyResolved = CustomWidgetNativeRenderer.ResolveIconAwareFontFamilySource(null, "\uE706");
        Assert.Contains("Segoe Fluent Icons", emptyResolved, StringComparison.Ordinal);
        Assert.Contains("Segoe MDL2 Assets", emptyResolved, StringComparison.Ordinal);

        string displayResolved = CustomWidgetNativeRenderer.ResolveIconAwareFontFamilySource(
            "Segoe UI Variable Display, Segoe UI",
            "\uE706");
        Assert.Equal(
            "Segoe UI Variable Display, Segoe UI, Segoe Fluent Icons, Segoe MDL2 Assets",
            displayResolved);

        Assert.Equal(
            displayResolved,
            CustomWidgetNativeRenderer.ResolveIconAwareFontFamilySource(displayResolved, "\uE706"));
    }
}
