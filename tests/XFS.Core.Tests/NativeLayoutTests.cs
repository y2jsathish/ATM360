using System.Runtime.InteropServices;
using Atm360.Xfs;
using Atm360.Xfs.Native;

namespace XfsTests;

public class NativeLayoutTests
{
    [Fact]
    public void WfsVersion_is_520_bytes_packed()
    {
        Assert.Equal(520, Marshal.SizeOf<WfsVersion>());
        Assert.Equal(0, (int)Marshal.OffsetOf<WfsVersion>(nameof(WfsVersion.Version)));
        Assert.Equal(2, (int)Marshal.OffsetOf<WfsVersion>(nameof(WfsVersion.LowVersion)));
        Assert.Equal(4, (int)Marshal.OffsetOf<WfsVersion>(nameof(WfsVersion.HighVersion)));
        Assert.Equal(6, (int)Marshal.OffsetOf<WfsVersion>(nameof(WfsVersion.Description)));
        Assert.Equal(6 + 257, (int)Marshal.OffsetOf<WfsVersion>(nameof(WfsVersion.SystemStatus)));
    }

    [Fact]
    public void WfsResult_layout_matches_the_offsets_XfsResultView_reads()
    {
        Assert.Equal(16, Marshal.SizeOf<WfsSystemTime>());
        Assert.Equal(XfsResultView.OffsetRequestId, (int)Marshal.OffsetOf<WfsResult>(nameof(WfsResult.RequestId)));
        Assert.Equal(XfsResultView.OffsetServiceHandle, (int)Marshal.OffsetOf<WfsResult>(nameof(WfsResult.Service)));
        Assert.Equal(XfsResultView.OffsetTimestamp, (int)Marshal.OffsetOf<WfsResult>(nameof(WfsResult.Timestamp)));
        Assert.Equal(XfsResultView.OffsetResultCode, (int)Marshal.OffsetOf<WfsResult>(nameof(WfsResult.Result)));
        Assert.Equal(XfsResultView.OffsetCommandOrEventId, (int)Marshal.OffsetOf<WfsResult>(nameof(WfsResult.CommandOrEventId)));
        Assert.Equal(XfsResultView.OffsetBuffer, (int)Marshal.OffsetOf<WfsResult>(nameof(WfsResult.Buffer)));
        Assert.Equal(XfsResultView.OffsetBuffer + nint.Size, Marshal.SizeOf<WfsResult>());
    }

    [Fact]
    public void Version_words_use_low_byte_major_high_byte_minor()
    {
        Assert.Equal((ushort)0x0A03, new XfsVersion(3, 10).ToWord());
        Assert.Equal(new XfsVersion(3, 30), XfsVersion.FromWord(0x1E03));
        Assert.Equal("3.30", new XfsVersion(3, 30).ToString());
        Assert.True(new XfsVersion(3, 30) > new XfsVersion(3, 10));
        Assert.True(new XfsVersion(2, 99) < new XfsVersion(3, 0));
    }

    [Fact]
    public void Version_range_packs_lowest_in_low_word_and_highest_in_high_word()
    {
        var range = new XfsVersionRange(new XfsVersion(3, 0), new XfsVersion(3, 30));
        Assert.Equal(0x1E030003u, range.ToDword());
        Assert.True(range.Contains(new XfsVersion(3, 10)));
        Assert.False(range.Contains(new XfsVersion(2, 0)));
        Assert.Throws<ArgumentException>(() => new XfsVersionRange(new XfsVersion(3, 30), new XfsVersion(3, 0)));
    }

    [Fact]
    public void Result_view_reads_header_and_payload()
    {
        var api = new FakeXfsNativeApi();
        var payload = BitConverter.GetBytes(0x01020304);
        var result = api.AllocateResult(77, 12, -14, 4, payload);
        try
        {
            var view = new XfsResultView(result);
            Assert.Equal(77u, view.RequestId);
            Assert.Equal((ushort)12, view.ServiceHandle);
            Assert.Equal((int)XfsResultCode.HardwareError, view.ResultCode);
            Assert.Equal(4u, view.CommandOrEventId);
            Assert.Equal(new DateTime(2026, 12, 9, 13, 30, 5, 250), view.TimestampLocal);
            Assert.Equal(0x01020304, XfsResultView.ReadInt32(view.Buffer));
        }
        finally
        {
            Assert.Equal(0, api.FreeResult(result));
        }

        Assert.Equal(0, api.OutstandingResults);
    }

    [Fact]
    public void Result_view_helpers_read_strings_and_pointer_arrays()
    {
        var s1 = Marshal.StringToHGlobalAnsi("vendor=Acme");
        var s2 = Marshal.StringToHGlobalAnsi("model=X1");
        var multi = Marshal.StringToHGlobalAnsi("a=1\0b=2\0\0");
        var array = Marshal.AllocHGlobal(nint.Size * 3);
        Marshal.WriteIntPtr(array, 0, s1);
        Marshal.WriteIntPtr(array, nint.Size, s2);
        Marshal.WriteIntPtr(array, nint.Size * 2, 0);
        try
        {
            Assert.Equal("vendor=Acme", XfsResultView.ReadAnsiString(s1));
            Assert.Null(XfsResultView.ReadAnsiString(0));
            var pointers = XfsResultView.ReadPointerArray(array);
            Assert.Equal(2, pointers.Length);
            Assert.Equal("model=X1", XfsResultView.ReadAnsiString(pointers[1]));
            Assert.Equal(["a=1", "b=2"], XfsResultView.ReadMultiString(multi));
            Assert.Empty(XfsResultView.ReadPointerArray(0));
        }
        finally
        {
            Marshal.FreeHGlobal(s1);
            Marshal.FreeHGlobal(s2);
            Marshal.FreeHGlobal(multi);
            Marshal.FreeHGlobal(array);
        }
    }

    [Fact]
    public void Safe_result_handle_frees_exactly_once_even_when_disposed_twice()
    {
        var api = new FakeXfsNativeApi();
        var result = api.AllocateResult(1, 1, 0, 0);
        var handle = new SafeXfsResultHandle(api, result);
        handle.Dispose();
        handle.Dispose();
        Assert.Equal(0, api.OutstandingResults);
        Assert.Equal(0, api.DoubleFrees);
    }

    [Fact]
    public void Input_buffer_is_zeroed_and_released()
    {
        using var input = XfsInput.Allocate(16);
        Assert.Equal(16, input.Length);
        Assert.All(XfsResultView.ReadBytes(input.Pointer, 16), b => Assert.Equal(0, b));
        var copy = XfsInput.FromBytes([1, 2, 3, 4]);
        Assert.Equal([1, 2, 3, 4], XfsResultView.ReadBytes(copy.Pointer, 4));
        copy.Dispose();
        Assert.Equal(0, copy.Pointer);
    }

    [Fact]
    public void Library_resolver_reports_unavailable_when_msxfs_is_missing()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.False(XfsLibraryResolver.IsAvailable());
    }
}
