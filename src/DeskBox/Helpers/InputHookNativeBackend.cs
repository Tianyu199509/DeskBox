using System.Runtime.InteropServices;

namespace DeskBox.Helpers;

internal enum InputHookNativeOperation : uint
{
    StartMouseLowLevel = 1,
    StopMouseLowLevel = 2,
    QueryAndDrainMouseLowLevel = 3
}

internal enum InputHookNativeCallFailure
{
    None,
    ModuleUnavailable,
    CapabilityUnavailable,
    MissingExport,
    InvalidInput,
    NativeFailure,
    InvalidNativeResult
}

internal readonly record struct InputHookNativeMouseSample(
    int PtX,
    int PtY,
    uint EventTime,
    uint Flags);

internal sealed record InputHookNativeCallResult(
    InputHookNativeCallFailure Failure,
    string Detail,
    uint Status,
    int OperationHResult,
    uint Win32Error,
    bool IsActive,
    uint ThreadId,
    ulong LastCallbackTicks,
    ulong MouseDownCount,
    ulong InjectedCount,
    ulong DroppedCount,
    uint DrainedSampleCount)
{
    internal bool Success => Failure == InputHookNativeCallFailure.None;
}

internal sealed unsafe partial class ShortcutNativeModule
{
    internal const ulong InputHookCapability = 1UL << 9;

    internal bool HasInputHookV1 => (Capabilities & InputHookCapability) != 0;

    private const uint InputHookStructVersion = 1;
    private const int InputHookMaxSampleCapacity = 32;
    private const string InputHookExport = "deskbox_input_hook_v1";

    private delegate* unmanaged[Cdecl]<NativeInputHookRequest*, NativeInputHookResult*, uint> _cachedInputHookExport;

    private bool TryResolveInputHookExport(
        out delegate* unmanaged[Cdecl]<NativeInputHookRequest*, NativeInputHookResult*, uint> export)
    {
        export = _cachedInputHookExport;
        if (export != null)
        {
            return true;
        }

        if (!NativeLibrary.TryGetExport(_module, InputHookExport, out nint address))
        {
            return false;
        }

        export = (delegate* unmanaged[Cdecl]<NativeInputHookRequest*, NativeInputHookResult*, uint>)(void*)address;
        _cachedInputHookExport = export;
        return true;
    }

    internal InputHookNativeCallResult StartMouseLowLevelHook(nint notifyEventHandle)
    {
        return InvokeInputHookCore(
            InputHookNativeOperation.StartMouseLowLevel,
            (ulong)(nuint)notifyEventHandle,
            Span<InputHookNativeMouseSample>.Empty);
    }

    internal InputHookNativeCallResult StopMouseLowLevelHook()
    {
        return InvokeInputHookCore(
            InputHookNativeOperation.StopMouseLowLevel,
            0,
            Span<InputHookNativeMouseSample>.Empty);
    }

    internal InputHookNativeCallResult QueryAndDrainMouseLowLevelHook(
        Span<InputHookNativeMouseSample> samples)
    {
        if (samples.Length > InputHookMaxSampleCapacity)
        {
            samples = samples[..InputHookMaxSampleCapacity];
        }

        return InvokeInputHookCore(
            InputHookNativeOperation.QueryAndDrainMouseLowLevel,
            0,
            samples);
    }

    private InputHookNativeCallResult InvokeInputHookCore(
        InputHookNativeOperation operation,
        ulong notifyEventHandle,
        Span<InputHookNativeMouseSample> destination)
    {
        if ((Capabilities & InputHookCapability) == 0)
        {
            return InputHookCallFailure(
                InputHookNativeCallFailure.CapabilityUnavailable,
                $"Native input hook capability 0x{InputHookCapability:X} is unavailable; module mask is 0x{Capabilities:X}.");
        }

        if (!TryResolveInputHookExport(out var hookExport))
        {
            return InputHookCallFailure(
                InputHookNativeCallFailure.MissingExport,
                $"The DeskBox native export '{InputHookExport}' is missing.");
        }

        NativeMouseDownSample* rawSamples = stackalloc NativeMouseDownSample[InputHookMaxSampleCapacity];
        bool useBuffer = operation == InputHookNativeOperation.QueryAndDrainMouseLowLevel && !destination.IsEmpty;

        var request = new NativeInputHookRequest
        {
            StructSize = (uint)sizeof(NativeInputHookRequest),
            StructVersion = InputHookStructVersion,
            Operation = (uint)operation,
            NotifyEventHandle = notifyEventHandle,
            SamplesBuffer = useBuffer ? rawSamples : null,
            SampleCapacity = useBuffer ? (uint)destination.Length : 0
        };
        var result = new NativeInputHookResult
        {
            StructSize = (uint)sizeof(NativeInputHookResult),
            StructVersion = InputHookStructVersion
        };

        uint returnedStatus = hookExport(&request, &result);
        if (result.StructSize != (uint)sizeof(NativeInputHookResult) ||
            result.StructVersion != InputHookStructVersion ||
            returnedStatus != result.Status ||
            result.IsActive > 1 ||
            result.Reserved1 != 0 ||
            result.Reserved2 != 0 ||
            result.DrainedSampleCount > request.SampleCapacity)
        {
            return FromInputHookResult(
                InputHookNativeCallFailure.InvalidNativeResult,
                $"Native input hook result envelope mismatch: return={returnedStatus}, status={result.Status}.",
                result);
        }

        if (result.Status != StatusOk)
        {
            return FromInputHookResult(
                InputHookNativeCallFailure.NativeFailure,
                $"Native input hook operation failed: status={result.Status}, win32={result.Win32Error}, hr=0x{result.OperationHResult:X8}.",
                result);
        }

        int count = (int)result.DrainedSampleCount;
        for (int i = 0; i < count; i++)
        {
            destination[i] = new InputHookNativeMouseSample(
                rawSamples[i].PtX,
                rawSamples[i].PtY,
                rawSamples[i].EventTime,
                rawSamples[i].Flags);
        }

        return FromInputHookResult(
            InputHookNativeCallFailure.None,
            string.Empty,
            result);
    }

    private static InputHookNativeCallResult InputHookCallFailure(
        InputHookNativeCallFailure failure,
        string detail) =>
        new(
            failure,
            detail,
            0,
            HResultNotAttempted,
            0,
            false,
            0,
            0,
            0,
            0,
            0,
            0);

    private static InputHookNativeCallResult FromInputHookResult(
        InputHookNativeCallFailure failure,
        string detail,
        NativeInputHookResult result) =>
        new(
            failure,
            detail,
            result.Status,
            result.OperationHResult,
            result.Win32Error,
            result.IsActive == 1,
            result.ThreadId,
            result.LastCallbackTicks,
            result.MouseDownCount,
            result.InjectedCount,
            result.DroppedCount,
            result.DrainedSampleCount);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeMouseDownSample
    {
        internal int PtX;
        internal int PtY;
        internal uint EventTime;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeInputHookRequest
    {
        internal uint StructSize;
        internal uint StructVersion;
        internal uint Operation;
        internal uint Flags;
        internal ulong NotifyEventHandle;
        internal NativeMouseDownSample* SamplesBuffer;
        internal uint SampleCapacity;
        internal uint Reserved0;
        internal ulong Reserved1;
        internal ulong Reserved2;
        internal ulong Reserved3;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeInputHookResult
    {
        internal uint StructSize;
        internal uint StructVersion;
        internal uint Status;
        internal int OperationHResult;
        internal uint Win32Error;
        internal uint IsActive;
        internal uint ThreadId;
        internal uint DrainedSampleCount;
        internal ulong LastCallbackTicks;
        internal ulong MouseDownCount;
        internal ulong InjectedCount;
        internal ulong DroppedCount;
        internal ulong Reserved1;
        internal ulong Reserved2;
    }
}

internal static class InputHookNativeBackend
{
    internal static bool TryGetModule(out ShortcutNativeModule? module)
    {
        ShortcutNativeLoadResult load = ShortcutNativeModule.Default;
        if (load.Success && load.Module is { HasInputHookV1: true } loaded)
        {
            module = loaded;
            return true;
        }

        module = null;
        return false;
    }
}
