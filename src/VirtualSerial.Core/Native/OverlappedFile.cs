using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VirtualSerial.Native;

/// <summary>
/// Async (IOCP based) ReadFile / WriteFile / DeviceIoControl / WaitCommEvent
/// over a handle opened with FILE_FLAG_OVERLAPPED.
/// </summary>
internal sealed class OverlappedFile : IDisposable
{
    private static readonly unsafe IOCompletionCallback s_callback = OnComplete;
    private readonly SafeFileHandle _handle;
    private readonly ThreadPoolBoundHandle _bound;
    private int _disposed;

    public OverlappedFile(SafeFileHandle handle)
    {
        _handle = handle;
        _bound = ThreadPoolBoundHandle.BindHandle(handle);
    }

    public SafeFileHandle Handle => _handle;

    public static OverlappedFile Open(string path)
    {
        var h = Win32.CreateFile(path, Win32.GENERIC_READ | Win32.GENERIC_WRITE, 0, IntPtr.Zero,
            Win32.OPEN_EXISTING, Win32.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (h.IsInvalid)
        {
            var ex = Win32.LastError($"Opening {path}");
            h.Dispose();
            throw ex;
        }
        return new OverlappedFile(h);
    }

    private sealed unsafe class Op
    {
        public readonly TaskCompletionSource<int> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public OverlappedFile Owner = null!;
        public NativeOverlapped* Ov;
        public MemoryHandle Pin1, Pin2;
        public uint* NativeValue;
        public uint ValueResult;
        public bool Done;
        public CancellationToken Token;
        public CancellationTokenRegistration Reg;

        public void Cancel()
        {
            lock (this)
            {
                if (!Done && Ov != null) Win32.CancelIoEx(Owner._handle, Ov);
            }
        }
    }

    private unsafe Task<int> Run(Op op, Func<IntPtr, bool> start, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.FromException<int>(new ObjectDisposedException(nameof(OverlappedFile)));
        op.Owner = this;
        op.Token = ct;
        op.Ov = _bound.AllocateNativeOverlapped(s_callback, op, null);
        bool ok = start((IntPtr)op.Ov);
        int err = ok ? 0 : Marshal.GetLastPInvokeError();
        if (!ok && err != Win32.ERROR_IO_PENDING)
        {
            _bound.FreeNativeOverlapped(op.Ov);
            op.Ov = null;
            Release(op);
            return Task.FromException<int>(MakeException(err));
        }
        // Completion (sync or async) is always delivered through the completion port.
        if (ct.CanBeCanceled) op.Reg = ct.UnsafeRegister(static o => ((Op)o!).Cancel(), op);
        return op.Tcs.Task;
    }

    private static unsafe void Release(Op op)
    {
        op.Pin1.Dispose();
        op.Pin2.Dispose();
        if (op.NativeValue != null)
        {
            op.ValueResult = *op.NativeValue;
            NativeMemory.Free(op.NativeValue);
            op.NativeValue = null;
        }
    }

    private static unsafe void OnComplete(uint errorCode, uint bytes, NativeOverlapped* ov)
    {
        var op = (Op)ThreadPoolBoundHandle.GetNativeOverlappedState(ov)!;
        lock (op)
        {
            op.Done = true;
            op.Owner._bound.FreeNativeOverlapped(ov);
            op.Ov = null;
        }
        op.Reg.Unregister();
        Release(op);
        switch ((int)errorCode)
        {
            case 0:
            case 258:   // WAIT_TIMEOUT (STATUS_TIMEOUT from serial reads)
            case 1460:  // ERROR_TIMEOUT
            case Win32.ERROR_SEM_TIMEOUT:
                op.Tcs.TrySetResult((int)bytes);
                break;
            case Win32.ERROR_HANDLE_EOF:
                op.Tcs.TrySetResult(0);
                break;
            case Win32.ERROR_OPERATION_ABORTED:
                if (op.Token.IsCancellationRequested) op.Tcs.TrySetCanceled(op.Token);
                else op.Tcs.TrySetException(new OperationCanceledException("I/O aborted"));
                break;
            default:
                op.Tcs.TrySetException(MakeException((int)errorCode));
                break;
        }
    }

    private static Exception MakeException(int err) =>
        new IOException(new Win32Exception(err).Message, new Win32Exception(err));

    public unsafe Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        var op = new Op { Pin1 = buffer.Pin() };
        var p = (byte*)op.Pin1.Pointer;
        int len = buffer.Length;
        return Run(op, ov => Win32.ReadFile(_handle, p, len, IntPtr.Zero, (NativeOverlapped*)ov), ct);
    }

    public unsafe Task<int> WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        var op = new Op { Pin1 = buffer.Pin() };
        var p = (byte*)op.Pin1.Pointer;
        int len = buffer.Length;
        return Run(op, ov => Win32.WriteFile(_handle, p, len, IntPtr.Zero, (NativeOverlapped*)ov), ct);
    }

    public async Task WriteAllAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        while (!buffer.IsEmpty)
        {
            int n = await WriteAsync(buffer, ct).ConfigureAwait(false);
            if (n <= 0) throw new IOException("Write made no progress");
            buffer = buffer[n..];
        }
    }

    public unsafe Task<int> IoctlAsync(uint code, ReadOnlyMemory<byte> input, Memory<byte> output, CancellationToken ct = default)
    {
        var op = new Op { Pin1 = input.Pin(), Pin2 = output.Pin() };
        var pi = (byte*)op.Pin1.Pointer;
        var po = (byte*)op.Pin2.Pointer;
        int li = input.Length, lo = output.Length;
        return Run(op, ov => Win32.DeviceIoControl(_handle, code, li == 0 ? null : pi, li, lo == 0 ? null : po, lo,
            IntPtr.Zero, (NativeOverlapped*)ov), ct);
    }

    public async Task<uint> WaitCommEventAsync(CancellationToken ct = default)
    {
        var (op, task) = StartWaitCommEvent(ct);
        await task.ConfigureAwait(false);
        return op.ValueResult;
    }

    private unsafe (Op, Task<int>) StartWaitCommEvent(CancellationToken ct)
    {
        var op = new Op { NativeValue = (uint*)NativeMemory.AllocZeroed(sizeof(uint)) };
        var p = op.NativeValue;
        return (op, Run(op, ov => Win32.WaitCommEvent(_handle, p, (NativeOverlapped*)ov), ct));
    }

    public unsafe void CancelAll()
    {
        if (!_handle.IsClosed) Win32.CancelIoEx(_handle, null);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        CancelAll();
        // _bound is intentionally not disposed: completions for cancelled I/O may
        // still arrive and must be able to free their NativeOverlapped.
        _handle.Dispose();
    }
}
