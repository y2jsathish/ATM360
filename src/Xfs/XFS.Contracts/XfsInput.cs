using System.Runtime.InteropServices;

namespace Atm360.Xfs;

/// <summary>
/// Unmanaged input for WFSGetInfo / WFSExecute (the lpQueryDetails and lpCmdData parameters).
/// Memory is zero-initialised, owned by this object and released deterministically. For asynchronous
/// calls the session keeps the object alive until the completion message arrives.
/// </summary>
public sealed class XfsInput : IDisposable
{
    private readonly HGlobalBuffer _buffer;

    private XfsInput(HGlobalBuffer buffer, int length)
    {
        _buffer = buffer;
        Length = length;
    }

    public int Length { get; }

    public nint Pointer => _buffer.IsClosed || _buffer.IsInvalid ? 0 : _buffer.DangerousGetHandle();

    public static XfsInput Allocate(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        var buffer = new HGlobalBuffer(length);
        return new XfsInput(buffer, length);
    }

    public static XfsInput FromBytes(ReadOnlySpan<byte> data)
    {
        var input = Allocate(data.Length);
        Marshal.Copy(data.ToArray(), 0, input.Pointer, data.Length);
        return input;
    }

    public static XfsInput FromStruct<T>(in T value)
        where T : unmanaged
    {
        var input = Allocate(Marshal.SizeOf<T>());
        Marshal.StructureToPtr(value, input.Pointer, fDeleteOld: false);
        return input;
    }

    public void Dispose() => _buffer.Dispose();

    private sealed class HGlobalBuffer : SafeBuffer
    {
        public HGlobalBuffer(int length)
            : base(ownsHandle: true)
        {
            SetHandle(Marshal.AllocHGlobal(length));
            Initialize((ulong)length);
            // zero fill so structures with unused fields are well defined
            var zeros = new byte[length];
            Marshal.Copy(zeros, 0, handle, length);
        }

        protected override bool ReleaseHandle()
        {
            Marshal.FreeHGlobal(handle);
            return true;
        }
    }
}
