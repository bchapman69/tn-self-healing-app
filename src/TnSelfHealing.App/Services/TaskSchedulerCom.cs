using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace TnSelfHealing.App.Services;

// Task Scheduler 2.0 (taskschd.dll) through the COM source generator, so nothing relies on runtime-generated
// marshalling and the interop survives native AOT. Each interface declares its methods in vtable order up to
// the last one used; the methods in between are placeholders and must not be reordered or removed.

[GeneratedComInterface]
[Guid("00020400-0000-0000-C000-000000000046")]
internal partial interface IDispatchSlots
{
    [PreserveSig]
    int GetTypeInfoCount(out uint count);

    [PreserveSig]
    int GetTypeInfo(uint index, uint lcid, out nint typeInfo);

    [PreserveSig]
    int GetIDsOfNames(nint riid, nint names, uint count, uint lcid, nint dispIds);

    [PreserveSig]
    int Invoke(int dispId, nint riid, uint lcid, ushort flags, nint parameters, nint result, nint exceptionInfo, nint argError);
}

/// <summary>A VARIANT passed by value. Left default it is VT_EMPTY, which is all these calls are given.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct EmptyVariant
{
    public ushort Type;
    public ushort Reserved1;
    public ushort Reserved2;
    public ushort Reserved3;
    public long Data1;
    public long Data2;
}

[GeneratedComInterface]
[Guid("2FABA4C7-4DA9-4013-9697-20CC3FD40F85")]
internal partial interface ITaskService : IDispatchSlots
{
    ITaskFolder GetFolder([MarshalAs(UnmanagedType.BStr)] string path);

    void GetRunningTasksSlot(int flags, out nint tasks);

    void NewTaskSlot(uint flags, out nint definition);

    void Connect(EmptyVariant serverName, EmptyVariant user, EmptyVariant domain, EmptyVariant password);
}

[GeneratedComInterface]
[Guid("8CFAC062-A080-4C15-9A88-AA7C2AF80DFC")]
internal partial interface ITaskFolder : IDispatchSlots
{
    void GetNameSlot(out nint name);

    void GetPathSlot(out nint path);

    void GetFolderSlot([MarshalAs(UnmanagedType.BStr)] string path, out nint folder);

    void GetFoldersSlot(int flags, out nint folders);

    void CreateFolderSlot([MarshalAs(UnmanagedType.BStr)] string path, EmptyVariant sddl, out nint folder);

    void DeleteFolderSlot([MarshalAs(UnmanagedType.BStr)] string path, int flags);

    IRegisteredTask GetTask([MarshalAs(UnmanagedType.BStr)] string path);
}

[GeneratedComInterface]
[Guid("9C86F320-DEE3-4DD1-B972-A303F26B061E")]
internal partial interface IRegisteredTask : IDispatchSlots
{
    void GetNameSlot(out nint name);

    void GetPathSlot(out nint path);

    void GetState(out int state);

    void GetEnabledSlot(out short enabled);

    void PutEnabledSlot(short enabled);

    void Run(EmptyVariant parameters, out nint runningTask);

    void RunExSlot(EmptyVariant parameters, int flags, int sessionId, [MarshalAs(UnmanagedType.BStr)] string user, out nint runningTask);

    void GetInstancesSlot(int flags, out nint instances);

    void GetLastRunTime(out double lastRunTime);

    void GetLastTaskResult(out int result);
}

/// <summary>TASK_STATE from taskschd.h.</summary>
internal enum TaskState
{
    Unknown = 0,
    Disabled = 1,
    Queued = 2,
    Ready = 3,
    Running = 4,
}

[SupportedOSPlatform("windows")]
internal static unsafe partial class TaskSchedulerNative
{
    private const uint ClsctxInprocServer = 1;
    private const uint CoinitMultithreaded = 0;

    private static readonly Guid TaskSchedulerClass = new("0F87369F-A4E5-4CFC-BD3E-73E6154572DD");
    private static readonly Guid TaskServiceIid = new("2FABA4C7-4DA9-4013-9697-20CC3FD40F85");
    private static readonly StrategyBasedComWrappers Wrappers = new();

    [LibraryImport("ole32.dll")]
    private static partial int CoInitializeEx(nint reserved, uint coInit);

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    /// <summary>Connects to the local Task Scheduler. The caller releases the service with <see cref="Release"/>.</summary>
    public static ITaskService Connect()
    {
        // A thread-pool thread may not have entered COM yet. The result is ignored on purpose: S_FALSE and
        // RPC_E_CHANGED_MODE both mean the thread is already usable, and there is no later uninitialize
        // because the objects are released from other threads.
        _ = CoInitializeEx(0, CoinitMultithreaded);

        Marshal.ThrowExceptionForHR(CoCreateInstance(TaskSchedulerClass, 0, ClsctxInprocServer, TaskServiceIid, out var pointer));
        var service = (ITaskService)Wrappers.GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.UniqueInstance);

        // The wrapper owns its own reference; drop the one CoCreateInstance returned.
        Marshal.Release(pointer);
        service.Connect(default, default, default, default);
        return service;
    }

    public static void Release(object? comObject)
    {
        if (comObject is ComObject wrapper)
        {
            wrapper.FinalRelease();
        }
    }

    public static void ReleasePointer(nint pointer)
    {
        if (pointer != 0)
        {
            Marshal.Release(pointer);
        }
    }
}
