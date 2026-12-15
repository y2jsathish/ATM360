using Atm360.Devices;
using Atm360.Devices.Vendors;
using Atm360.Devices.Xfs;
using Atm360.Xfs;

namespace DeviceTests;

/// <summary>
/// CIM-001..005, 008 and 010. These use fake XFS responses built from the same constants as the code under test, so they prove the
/// selection and translation LOGIC. They do not prove the numbers against a DN service provider; only the DN200V retest does that.
/// </summary>
public class CimBehaviourTests
{
    [Fact] // CIM-001
    public async Task A_cash_acceptor_sends_only_the_CIM_status_category_never_the_CDM_one()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cim);
        s.Responses[1301] = () => f.Wire.Alloc(Payloads.Cim(0).ToArray());
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s));

        var status = await d.ReadStatusAsync();

        Assert.Equal([1301u], s.Requested);
        Assert.DoesNotContain(301u, s.Requested);
        Assert.DoesNotContain(303u, s.Requested);
        Assert.Equal(DeviceClass.CashAcceptor, status.DeviceClass);
    }

    [Fact] // CIM-002
    public async Task The_CIM_status_structure_is_decoded_field_by_field()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cim);
        s.Responses[1301] = () => f.Wire.Alloc(Payloads.Cim(device: 0, door: 2, acceptor: 2).ToArray());
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s));

        var status = await d.ReadStatusAsync();

        Assert.Equal(DeviceState.Online, status.State);
        Assert.Equal(DoorState.Open, status.SafeDoor);
        Assert.Equal(ModuleState.Stopped, status.Acceptor);
        Assert.Contains(DeviceSignal.SafeDoorOpen, status.Signals);
        Assert.Equal(0, status.RawDeviceCode);
        Assert.False(status.CashUnitsReported); // cash units are not read until the CIM category is confirmed; never inferred
    }

    [Fact] // CIM-003 / CIM-005
    public void Service_class_follows_the_device_class_and_CDM_and_CIM_never_share_a_category()
    {
        Assert.Equal(XfsServiceClass.Cim, XfsDeviceFactory.PrimaryClass(DeviceClass.CashAcceptor));
        Assert.Equal(XfsServiceClass.Cdm, XfsDeviceFactory.PrimaryClass(DeviceClass.CashDispenser));
        Assert.Equal(XfsServiceClass.Cdm, XfsDeviceFactory.PrimaryClass(DeviceClass.CashRecycler));
    }

    [Fact] // CIM-004
    public async Task The_cash_dispenser_still_reads_CDM_status_then_CDM_cash_units()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cdm);
        s.Responses[301] = () => f.Wire.Alloc(Payloads.Cdm(0).ToArray());
        s.Failures[303] = new XfsProtocolException("x", (int)XfsResultCode.UnsupportedCategory, "WFSGetInfo");
        await using var d = new XfsCashDispenser(f.Deps(DeviceClass.CashDispenser, s));
        await d.ReadStatusAsync();
        Assert.Equal([301u, 303u], s.Requested);
    }

    [Fact] // CIM-005
    public async Task A_recycler_whose_CIM_half_rejects_the_category_still_reports_the_dispenser_and_marks_the_acceptor_not_reported()
    {
        await using var f = new DeviceTestsFixture();
        var cdm = f.Session(XfsServiceClass.Cdm, 10);
        cdm.Responses[301] = () => f.Wire.Alloc(Payloads.Cdm(0).ToArray());
        cdm.Failures[303] = new XfsProtocolException("x", (int)XfsResultCode.UnsupportedCategory, "WFSGetInfo");
        var cim = f.Session(XfsServiceClass.Cim, 11);
        cim.Failures[1301] = new XfsProtocolException("bad", (int)XfsResultCode.InvalidCategory, "WFSGetInfo");
        await using var d = new XfsCashRecycler(f.Deps(DeviceClass.CashRecycler, cdm, cim));

        var status = await d.ReadStatusAsync();

        Assert.Equal(DeviceState.Online, status.State);
        Assert.False(status.AcceptorReported);
        Assert.Equal(ModuleState.Unknown, status.Acceptor);
    }

    [Fact] // CIM-005
    public async Task A_recycler_with_a_working_CIM_half_reports_both_sides()
    {
        await using var f = new DeviceTestsFixture();
        var cdm = f.Session(XfsServiceClass.Cdm, 10);
        cdm.Responses[301] = () => f.Wire.Alloc(Payloads.Cdm(0).ToArray());
        cdm.Failures[303] = new XfsProtocolException("x", (int)XfsResultCode.UnsupportedCategory, "WFSGetInfo");
        var cim = f.Session(XfsServiceClass.Cim, 11);
        cim.Responses[1301] = () => f.Wire.Alloc(Payloads.Cim(0, acceptor: 0).ToArray());
        await using var d = new XfsCashRecycler(f.Deps(DeviceClass.CashRecycler, cdm, cim));
        var status = await d.ReadStatusAsync();
        Assert.True(status.AcceptorReported);
        Assert.Equal(ModuleState.Ok, status.Acceptor);
    }

    [Theory] // CIM-008
    [InlineData(3, ModuleState.Unknown)]
    [InlineData(77, ModuleState.Unknown)]
    public async Task An_unknown_or_unmapped_acceptor_code_stays_Unknown_and_is_never_reported_healthy(int code, ModuleState expected)
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cim);
        s.Responses[1301] = () => f.Wire.Alloc(Payloads.Cim(0, acceptor: code).ToArray());
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s));
        var status = await d.ReadStatusAsync();
        Assert.Equal(expected, status.Acceptor);
        Assert.NotEqual(ModuleState.Ok, status.Acceptor);
    }

    [Fact] // CIM-010
    public async Task A_result_with_no_buffer_is_a_protocol_error_not_a_healthy_status()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cim);
        s.Responses[1301] = () => f.Wire.Alloc([]);
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s));
        await Assert.ThrowsAnyAsync<Exception>(() => d.ReadStatusAsync());
    }

    [Fact] // CIM-010
    public async Task A_truncated_CIM_structure_is_rejected()
    {
        await using var f = new DeviceTestsFixture();
        var s = f.Session(XfsServiceClass.Cim);
        s.Responses[1301] = () => f.Wire.Alloc([0, 0]);
        await using var d = new XfsCashAcceptor(f.Deps(DeviceClass.CashAcceptor, s));
        await Assert.ThrowsAnyAsync<Exception>(() => d.ReadStatusAsync());
    }
}
