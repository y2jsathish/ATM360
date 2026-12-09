using Atm360.Xfs;
using Atm360.Xfs.Core;

namespace XfsTests;

public class ErrorTranslatorTests
{
    [Theory]
    [InlineData(XfsResultCode.Timeout, typeof(XfsTransientException))]
    [InlineData(XfsResultCode.DeviceNotReady, typeof(XfsTransientException))]
    [InlineData(XfsResultCode.ConnectionLost, typeof(XfsTransientException))]
    [InlineData(XfsResultCode.HardwareError, typeof(XfsDeviceFaultException))]
    [InlineData(XfsResultCode.ServiceNotFound, typeof(XfsConfigurationException))]
    [InlineData(XfsResultCode.ApiVersionTooHigh, typeof(XfsConfigurationException))]
    [InlineData(XfsResultCode.InvalidCategory, typeof(XfsProtocolException))]
    [InlineData(XfsResultCode.UnsupportedCommand, typeof(XfsProtocolException))]
    [InlineData(XfsResultCode.InternalError, typeof(XfsFatalException))]
    [InlineData(XfsResultCode.NotStarted, typeof(XfsFatalException))]
    [InlineData(XfsResultCode.Canceled, typeof(XfsCancelledException))]
    public void General_codes_map_to_the_exception_taxonomy(XfsResultCode code, Type expected)
    {
        var ex = XfsErrorTranslator.Translate((int)code, "WFSGetInfo", 7);
        Assert.IsType(expected, ex);
        Assert.Equal((int)code, ex.ResultCode);
        Assert.Equal("WFSGetInfo", ex.Operation);
        Assert.Equal((ushort)7, ex.ServiceHandle);
        Assert.Contains(code.ToString(), ex.Message);
    }

    [Fact]
    public void Class_specific_errors_are_device_faults_and_decode_class_and_index()
    {
        // a CDM (class 3) error number 4 is -(300 + 4)
        var ex = XfsErrorTranslator.Translate(-304, "WFSGetInfo");
        Assert.IsType<XfsDeviceFaultException>(ex);
        Assert.True(XfsResultCodes.TryGetClassError(-304, out var cls, out var index));
        Assert.Equal(XfsServiceClass.Cdm, cls);
        Assert.Equal(4, index);
        Assert.Contains("ClassError(Cdm, 4)", ex.Message);
        Assert.False(XfsResultCodes.TryGetClassError((int)XfsResultCode.Timeout, out _, out _));
    }

    [Fact]
    public void Unknown_small_codes_are_fatal_and_success_is_not_an_error()
    {
        Assert.IsType<XfsFatalException>(XfsErrorTranslator.Translate(-99, "X"));
        Assert.Throws<ArgumentException>(() => XfsErrorTranslator.Translate(0, "X"));
        XfsErrorTranslator.ThrowIfFailed(0, "X");
        XfsErrorTranslator.ThrowIfFailed(5, "X");
    }

    [Fact]
    public void Every_defined_code_is_classified_without_throwing()
    {
        foreach (var code in Enum.GetValues<XfsResultCode>().Where(c => c != XfsResultCode.Success))
        {
            Assert.NotNull(XfsErrorTranslator.Translate((int)code, "Op"));
        }
    }

    [Fact]
    public void Transient_flag_is_only_set_for_transient_errors()
    {
        Assert.True(XfsErrorTranslator.Translate((int)XfsResultCode.Timeout, "Op").IsTransient);
        Assert.False(XfsErrorTranslator.Translate((int)XfsResultCode.HardwareError, "Op").IsTransient);
    }
}
