using System.Text.Json;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Regression tests for CW-2 B-01: a failure while building the script input payload must
/// surface as a failed script result for that one invocation, never as an exception that
/// escapes into the caller's thread (UI thread / DispatcherQueueTimer tick).
/// </summary>
public sealed class CustomWidgetScriptEnginePayloadIsolationTests
{
    private const string Source = "export function onTick(ctx) { ctx.state.t = '1'; }";

    private static CustomWidgetScriptExecutionInput CreateInput(CustomWidgetScriptEventPayload? @event = null) =>
        new() { Event = @event };

    private static CustomWidgetCompiledScript CompileOnTick()
    {
        CustomWidgetScriptCompileResult compile = CustomWidgetScriptEngine.Compile(Source);
        Assert.True(compile.IsSuccess, compile.ErrorMessage);
        return compile.Compiled!;
    }

    [Fact]
    public void Execute_NonFiniteEventCoordinate_ReturnsScriptErrorInsteadOfThrowing()
    {
        CustomWidgetCompiledScript compiled = CompileOnTick();

        CustomWidgetScriptExecutionResult result = CustomWidgetScriptEngine.Execute(
            compiled,
            "onTick",
            CreateInput(new CustomWidgetScriptEventPayload { NormX = double.NaN }));

        Assert.False(result.IsSuccess);
        Assert.False(result.Invoked);
        Assert.Equal(CustomWidgetScriptStatus.Error, result.Status);
        Assert.Contains("onTick", result.ErrorMessage ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public void Execute_InfiniteEventCoordinate_ReturnsScriptErrorInsteadOfThrowing()
    {
        CustomWidgetCompiledScript compiled = CompileOnTick();

        CustomWidgetScriptExecutionResult result = CustomWidgetScriptEngine.Execute(
            compiled,
            "onTick",
            CreateInput(new CustomWidgetScriptEventPayload { NormY = double.PositiveInfinity }));

        Assert.False(result.IsSuccess);
        Assert.Equal(CustomWidgetScriptStatus.Error, result.Status);
    }

    [Fact]
    public void Execute_FiniteEventCoordinate_StillReachesTheEngine()
    {
        CustomWidgetCompiledScript compiled = CompileOnTick();

        CustomWidgetScriptExecutionResult result = CustomWidgetScriptEngine.Execute(
            compiled,
            "onTick",
            CreateInput(new CustomWidgetScriptEventPayload { NormX = 0.25, NormY = 0.75 }));

        // The payload was accepted; whatever happens next is decided by the native engine
        // (Ok when deskbox_qjs is present), never by the payload isolation guard.
        Assert.NotEqual(CustomWidgetScriptStatus.Error, result.Status);
        Assert.True(result.IsSuccess, result.ErrorMessage);
        Assert.True(result.Invoked);
    }

    [Fact]
    public void Execute_PayloadFailure_PreservesPreviousComputedAndKeepsEngineUsable()
    {
        CustomWidgetCompiledScript compiled = CompileOnTick();
        var previousComputed = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            ["badge"] = CustomWidgetScriptEngine.CreateStringJsonElement("N-1")
        };

        CustomWidgetScriptExecutionResult failed = CustomWidgetScriptEngine.Execute(
            compiled,
            "onTick",
            new CustomWidgetScriptExecutionInput
            {
                Computed = previousComputed,
                Event = new CustomWidgetScriptEventPayload { NormX = double.NaN }
            });
        CustomWidgetScriptExecutionResult recovered = CustomWidgetScriptEngine.Execute(
            compiled,
            "onTick",
            new CustomWidgetScriptExecutionInput { Computed = previousComputed });

        Assert.False(failed.IsSuccess);
        Assert.Equal("N-1", failed.Computed["badge"].GetString());
        // The thread-static payload buffer was reset after the failure, so the next call
        // starts from a clean buffer and succeeds as usual.
        Assert.True(recovered.IsSuccess, recovered.ErrorMessage);
        Assert.True(recovered.Invoked);
        Assert.Equal("1", recovered.StateSet["t"]);
    }

    [Fact]
    public void Execute_ComputedMutatedDuringEnumeration_StillReturnsDeliverableError()
    {
        CustomWidgetCompiledScript compiled = CompileOnTick();

        CustomWidgetScriptExecutionResult result = CustomWidgetScriptEngine.Execute(
            compiled,
            "onTick",
            new CustomWidgetScriptExecutionInput
            {
                Computed = new ThrowingOnEnumerateDictionary(),
                Event = new CustomWidgetScriptEventPayload { NormX = double.NaN }
            });

        Assert.False(result.IsSuccess);
        Assert.Equal(CustomWidgetScriptStatus.Error, result.Status);
        Assert.NotNull(result.Computed);
        Assert.Empty(result.Computed);
        Assert.NotNull(result.ErrorMessage);
    }

    private sealed class ThrowingOnEnumerateDictionary : IReadOnlyDictionary<string, JsonElement>
    {
        public JsonElement this[string key] => throw new InvalidOperationException("mutated");

        public IEnumerable<string> Keys => throw new InvalidOperationException("mutated");

        public IEnumerable<JsonElement> Values => throw new InvalidOperationException("mutated");

        public int Count => 0;

        public bool ContainsKey(string key) => false;

        public bool TryGetValue(string key, out JsonElement value)
        {
            value = default;
            return false;
        }

        public IEnumerator<KeyValuePair<string, JsonElement>> GetEnumerator() =>
            throw new InvalidOperationException("Collection was modified; enumeration operation may not execute.");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
