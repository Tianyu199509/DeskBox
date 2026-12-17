using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace DeskBox.Platform;

/// <summary>Desktop IDataTransferManagerInterop, bound to the initiating widget HWND.</summary>
internal static class FileShareInterop
{
    private static readonly HashSet<nint> Pending = [];

    internal static async Task ShowAsync(nint owner, IReadOnlyList<IStorageItem> files)
    {
        if (owner == 0 || files.Count == 0 || !Pending.Add(owner)) return;
        DataTransferManager? manager = null;
        var supplied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Supply(DataTransferManager sender, DataRequestedEventArgs args)
        {
            try
            {
                args.Request.Data.Properties.Title = files.Count == 1 ? files[0].Name : "DeskBox";
                args.Request.Data.SetStorageItems(files);
                supplied.TrySetResult();
            }
            catch (Exception ex) { supplied.TrySetException(ex); }
        }
        try
        {
            using var interop = WinRT.ActivationFactory.Get(
                "Windows.ApplicationModel.DataTransfer.DataTransferManager",
                new Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8"));
            Show(interop.ThisPtr);
            var completed = await Task.WhenAny(supplied.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            await completed;

            unsafe void Show(nint self)
            {
                // ShObjIdl_core.h: GetForWindow and ShowShareUIForWindow follow IUnknown.
                nint* methods = *(nint**)self;
                var get = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)methods[3];
                var show = (delegate* unmanaged[Stdcall]<nint, nint, int>)methods[4];
                Guid iid = new("a5caee9b-8708-49d1-8d36-67d25a8da00c");
                nint result = 0;
                Marshal.ThrowExceptionForHR(get(self, owner, &iid, &result));
                try { manager = WinRT.MarshalInterface<DataTransferManager>.FromAbi(result); }
                finally { if (result != 0) Marshal.Release(result); }
                manager.DataRequested += Supply;
                Marshal.ThrowExceptionForHR(show(self, owner));
            }
        }
        finally
        {
            Pending.Remove(owner);
            if (manager is not null) manager.DataRequested -= Supply;
        }
    }
}
