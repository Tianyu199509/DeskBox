using System.Runtime.InteropServices;
using DeskBox.Helpers;

namespace DeskBox.Tests;

/// <summary>
/// Drives the generated IDropTarget vtable stubs directly (the technique of
/// <see cref="NativeDropTargetComInteropTests"/>) and proves that an exception
/// raised by a subscriber or a provider inside a callback is contained at the
/// COM boundary: the stub returns S_OK, the effect slot is cleared, and the
/// target stays usable for the rest of the gesture.
/// </summary>
public sealed class NativeDropTargetCallbackExceptionGuardTests
{
    private const uint AllowedEffects =
        NativeDropEffectPolicy.Copy | NativeDropEffectPolicy.Move | NativeDropEffectPolicy.Link;

    [Fact]
    public void DragEnter_WhenSubscriberThrows_ReturnsSuccessWithNoneEffect()
    {
        using var owner = new NativeDropTarget(0);
        var target = new NativeDropTargetComObject(owner);
        owner.DragEnterEvent += (_, _, _) =>
            throw new InvalidOperationException("DragEnter subscriber failed");

        nint pointer = NativeDropTargetComInterop.AcquireInterfacePointer(target);
        try
        {
            DragEnterCallback dragEnter = GetSlot<DragEnterCallback>(Marshal.ReadIntPtr(pointer), 3);
            uint effect = AllowedEffects;

            Assert.Equal(0, dragEnter(pointer, 0, 0, CreatePoint(), ref effect));
            Assert.Equal(NativeDropEffectPolicy.None, effect);
            Assert.Equal(0, DeskBox.Platform.CallbackDepth.Depth);
            Assert.False(owner.HasFileData);
            Assert.Equal(0L, owner.ActiveGestureId);
        }
        finally
        {
            NativeDropTargetComInterop.ReleaseInterfacePointer(pointer);
            GC.KeepAlive(target);
        }
    }

    [Fact]
    public void DragOver_WhenSubscriberThrows_ReturnsSuccessWithNoneEffect()
    {
        using var owner = new NativeDropTarget(0);
        var target = new NativeDropTargetComObject(owner);
        owner.DragOverEvent += (_, _) =>
            throw new InvalidOperationException("DragOver subscriber failed");

        nint pointer = NativeDropTargetComInterop.AcquireInterfacePointer(target);
        try
        {
            DragOverCallback dragOver = GetSlot<DragOverCallback>(Marshal.ReadIntPtr(pointer), 4);
            uint effect = AllowedEffects;

            Assert.Equal(0, dragOver(pointer, 0, CreatePoint(), ref effect));
            Assert.Equal(NativeDropEffectPolicy.None, effect);
            Assert.Equal(0, DeskBox.Platform.CallbackDepth.Depth);
        }
        finally
        {
            NativeDropTargetComInterop.ReleaseInterfacePointer(pointer);
            GC.KeepAlive(target);
        }
    }

    [Fact]
    public void DragLeave_WhenSubscriberThrows_ReturnsSuccess()
    {
        using var owner = new NativeDropTarget(0);
        var target = new NativeDropTargetComObject(owner);
        owner.DragLeaveEvent += () =>
            throw new InvalidOperationException("DragLeave subscriber failed");

        nint pointer = NativeDropTargetComInterop.AcquireInterfacePointer(target);
        try
        {
            DragLeaveCallback dragLeave = GetSlot<DragLeaveCallback>(Marshal.ReadIntPtr(pointer), 5);

            Assert.Equal(0, dragLeave(pointer));
            Assert.Equal(0, dragLeave(pointer));
            Assert.Equal(0, DeskBox.Platform.CallbackDepth.Depth);
        }
        finally
        {
            NativeDropTargetComInterop.ReleaseInterfacePointer(pointer);
            GC.KeepAlive(target);
        }
    }

    [Fact]
    public void DragEnter_WhenDefaultMoveProviderThrows_ReturnsSuccessWithNoneEffect()
    {
        using var owner = new NativeDropTarget(
            0,
            defaultMoveProvider: () => throw new InvalidOperationException("settings unavailable"));
        var target = new NativeDropTargetComObject(owner);

        nint pointer = NativeDropTargetComInterop.AcquireInterfacePointer(target);
        try
        {
            nint vtable = Marshal.ReadIntPtr(pointer);
            DragEnterCallback dragEnter = GetSlot<DragEnterCallback>(vtable, 3);
            DragOverCallback dragOver = GetSlot<DragOverCallback>(vtable, 4);
            uint effect = AllowedEffects;

            Assert.Equal(0, dragEnter(pointer, 0, 0, CreatePoint(), ref effect));
            Assert.Equal(NativeDropEffectPolicy.None, effect);

            effect = AllowedEffects;
            Assert.Equal(0, dragOver(pointer, 0, CreatePoint(), ref effect));
            Assert.Equal(NativeDropEffectPolicy.None, effect);
            Assert.Equal(0, DeskBox.Platform.CallbackDepth.Depth);
        }
        finally
        {
            NativeDropTargetComInterop.ReleaseInterfacePointer(pointer);
            GC.KeepAlive(target);
        }
    }

    [Fact]
    public void Target_StaysUsableForTheRestOfTheGestureAfterAFailedCallback()
    {
        using var owner = new NativeDropTarget(0);
        var target = new NativeDropTargetComObject(owner);
        int overCalls = 0;
        bool leaveRaised = false;
        owner.DragEnterEvent += (_, _, _) =>
            throw new InvalidOperationException("DragEnter subscriber failed");
        owner.DragOverEvent += (_, _) =>
        {
            overCalls++;
            if (overCalls == 1)
            {
                throw new InvalidOperationException("first DragOver failed");
            }
        };
        owner.DragLeaveEvent += () => leaveRaised = true;

        nint pointer = NativeDropTargetComInterop.AcquireInterfacePointer(target);
        try
        {
            nint vtable = Marshal.ReadIntPtr(pointer);
            DragEnterCallback dragEnter = GetSlot<DragEnterCallback>(vtable, 3);
            DragOverCallback dragOver = GetSlot<DragOverCallback>(vtable, 4);
            DragLeaveCallback dragLeave = GetSlot<DragLeaveCallback>(vtable, 5);
            DropCallback drop = GetSlot<DropCallback>(vtable, 6);
            NativeDropTarget.POINT point = CreatePoint();
            uint effect = AllowedEffects;

            Assert.Equal(0, dragEnter(pointer, 0, 0, point, ref effect));
            Assert.Equal(NativeDropEffectPolicy.None, effect);

            effect = AllowedEffects;
            Assert.Equal(0, dragOver(pointer, 0, point, ref effect));
            Assert.Equal(NativeDropEffectPolicy.None, effect);

            effect = AllowedEffects;
            Assert.Equal(0, dragOver(pointer, 0, point, ref effect));
            Assert.Equal(2, overCalls);

            // Drop without file data is a plain refusal; it must still run
            // cleanly on a target whose earlier callbacks failed.
            effect = AllowedEffects;
            Assert.Equal(0, drop(pointer, 0, 0, point, ref effect));
            Assert.Equal(NativeDropEffectPolicy.None, effect);

            Assert.Equal(0, dragLeave(pointer));
            Assert.True(leaveRaised);
            Assert.Equal(0, DeskBox.Platform.CallbackDepth.Depth);
        }
        finally
        {
            NativeDropTargetComInterop.ReleaseInterfacePointer(pointer);
            GC.KeepAlive(target);
        }
    }

    /// <summary>
    /// Text pin, not a behavior test: the Drop catch cannot be reached without
    /// a real COM data object (every raising branch needs CF_HDROP or virtual
    /// file data), so the contract is pinned to the source instead. The
    /// effect slot must be cleared before returning, because the caller passes
    /// the allowed-effects mask in — Move bit included.
    /// </summary>
    [Fact]
    public void DropCallback_RefusesTheGestureWhenAnExceptionEscapes()
    {
        string source = ReadRepositoryFile("src/DeskBox/Helpers/NativeDropTarget.cs");

        int dropStart = source.IndexOf(
            "internal int OnDrop(",
            StringComparison.Ordinal);
        int dropEnd = source.IndexOf(
            "private int OnDropCore(",
            StringComparison.Ordinal);
        Assert.True(dropStart >= 0 && dropEnd > dropStart);
        string dropCallback = source[dropStart..dropEnd];

        Assert.Contains("catch (Exception ex)", dropCallback, StringComparison.Ordinal);
        Assert.Contains(
            "return FailCallback(\"Drop\", ex, ref effect);",
            dropCallback,
            StringComparison.Ordinal);
        Assert.Contains(
            "WritePerformedDropEffect(dataObject, NativeDropEffectPolicy.None);",
            dropCallback,
            StringComparison.Ordinal);
        Assert.Contains(
            "WriteLogicalPerformedDropEffect(dataObject, NativeDropEffectPolicy.None);",
            dropCallback,
            StringComparison.Ordinal);

        int failStart = dropCallback.IndexOf(
            "private int FailCallback(string callback, Exception ex, ref uint effect)",
            StringComparison.Ordinal);
        Assert.True(failStart >= 0);
        string failMethod = dropCallback[failStart..];
        Assert.Contains(
            "effect = NativeDropEffectPolicy.None;",
            failMethod,
            StringComparison.Ordinal);
        Assert.Contains("return S_OK;", failMethod, StringComparison.Ordinal);
    }

    /// <summary>
    /// Text pin, not a behavior test: the worker loop runs forever on a
    /// blocking collection, so the guard is pinned to the source. A job
    /// exception that ended the loop would leave every later drop queued
    /// behind a dead thread after the source had already been receipted.
    /// </summary>
    [Fact]
    public void MaterializationWorkerLoop_SurvivesAJobException()
    {
        string source = ReadRepositoryFile(
            "src/DeskBox/Helpers/NativeDropMaterializationWorker.cs");

        string compact = StripWhitespace(source);
        Assert.Contains(
            "try{RunJob(job);}catch(Exceptionex)",
            compact,
            StringComparison.Ordinal);
    }

    /// <summary>
    /// Text pin, not a behavior test: the completion hand-off to the UI thread
    /// is an async lambda on the dispatcher queue. The off-thread caller waits
    /// on the completion source, so it must be released even when the UI
    /// completion throws or the queue refuses the work.
    /// </summary>
    [Fact]
    public void TrackedImportCompletion_ReleasesTheOffThreadCallerOnFault()
    {
        string source = ReadRepositoryFile(
            "src/DeskBox/Controls/WidgetContents/FileSurfaceContent.ImportProgress.cs");

        int methodStart = source.IndexOf(
            "private async Task CompleteTrackedImportAsync(",
            StringComparison.Ordinal);
        Assert.True(methodStart >= 0);
        string compact = StripWhitespace(source[methodStart..]);

        int enqueueIndex = compact.IndexOf(
            "if(!DispatcherQueue.TryEnqueue(async()=>",
            StringComparison.Ordinal);
        int awaitIndex = compact.IndexOf(
            "awaitCompleteTrackedImportAsync(completionState);",
            StringComparison.Ordinal);

        Assert.True(enqueueIndex >= 0, "the enqueue result must be checked");
        Assert.True(awaitIndex > enqueueIndex);

        int finallyIndex = compact.IndexOf("finally{", awaitIndex, StringComparison.Ordinal);
        int setResultIndex = compact.IndexOf(
            "completion.TrySetResult(true);",
            StringComparison.Ordinal);
        int awaitTaskIndex = compact.IndexOf("awaitcompletion.Task;", StringComparison.Ordinal);

        Assert.True(finallyIndex > awaitIndex, "the completion must run under try/finally");
        Assert.True(setResultIndex > finallyIndex);
        Assert.True(awaitTaskIndex > setResultIndex);
    }

    private static NativeDropTarget.POINT CreatePoint() => new() { X = 41, Y = 73 };

    private static string StripWhitespace(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (char character in value)
        {
            if (!char.IsWhiteSpace(character))
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }

    private static TDelegate GetSlot<TDelegate>(nint vtable, int slot)
        where TDelegate : Delegate
    {
        nint functionPointer = Marshal.ReadIntPtr(vtable, slot * IntPtr.Size);
        return Marshal.GetDelegateForFunctionPointer<TDelegate>(functionPointer);
    }

    private static string ReadRepositoryFile(string relativePath) =>
        File.ReadAllText(TestPaths.FromRepository(relativePath));

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DragEnterCallback(
        nint self,
        nint dataObject,
        uint keyState,
        NativeDropTarget.POINT point,
        ref uint effect);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DragOverCallback(
        nint self,
        uint keyState,
        NativeDropTarget.POINT point,
        ref uint effect);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DragLeaveCallback(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DropCallback(
        nint self,
        nint dataObject,
        uint keyState,
        NativeDropTarget.POINT point,
        ref uint effect);
}
