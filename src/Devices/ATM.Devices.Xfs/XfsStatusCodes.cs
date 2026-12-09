using Atm360.Xfs;

namespace Atm360.Devices.Xfs;

// =====================================================================================================================
// [verify] Every numeric constant and structure offset in this file was written from the CEN/XFS 3.x specification
// without access to the xfsapi.h / xfs*.h headers of your installation. They are deliberately collected in this single
// file (plus the sequential field order in Translators.cs) so that confirming them is a review of one file. The unit
// tests prove the translation LOGIC; they cannot prove these numbers, because the tests build their buffers from the
// same constants. Confirm against the headers shipped with each vendor's XFS SDK before the first lab run.
// =====================================================================================================================

/// <summary>Information category numbers (WFS_INF_*): service class number x 100 + index.</summary>
internal static class XfsCategories
{
    public static uint Status(XfsServiceClass serviceClass) => (uint)serviceClass * 100 + 1;

    public const uint CdmCashUnitInfo = 303;
}

internal static class XfsDeviceCodes
{
    public const ushort Online = 0;
    public const ushort Offline = 1;
    public const ushort PowerOff = 2;
    public const ushort NoDevice = 3;
    public const ushort HardwareError = 4;
    public const ushort UserError = 5;
    public const ushort Busy = 6;
    public const ushort FraudAttempt = 7;
    public const ushort PotentialFraud = 8;
}

internal static class XfsIdcCodes
{
    public const ushort MediaPresent = 0, MediaNotPresent = 1, MediaJammed = 2, MediaNotSupported = 3, MediaUnknown = 4, MediaEntering = 5, MediaLatched = 6;
    public const ushort RetainOk = 0, RetainNotSupported = 1, RetainFull = 2, RetainHigh = 3, RetainMissing = 4;
}

internal static class XfsCdmCodes
{
    public const ushort DoorNotSupported = 1, DoorOpen = 2, DoorClosed = 3, DoorUnknown = 4;
    public const ushort DispOk = 0, DispUnitState = 1, DispUnitError = 2, DispUnitStopped = 3, DispUnitUnknown = 4;

    public const ushort UnitOk = 0, UnitFull = 1, UnitHigh = 2, UnitLow = 3, UnitEmpty = 4, UnitInoperative = 5, UnitMissing = 6, UnitNoValue = 7, UnitNoReference = 8, UnitManipulated = 9;

    public const ushort TypeNotApplicable = 1, TypeRejectCassette = 2, TypeBillCassette = 3, TypeCoinCylinder = 4, TypeCoinDispenser = 5, TypeRetractCassette = 6, TypeRecycling = 12;
}

internal static class XfsCimCodes
{
    public const ushort DoorNotSupported = 1, DoorOpen = 2, DoorClosed = 3, DoorUnknown = 4;
    public const ushort AccOk = 0, AccUnitState = 1, AccUnitStopped = 2, AccUnitUnknown = 3;
}

internal static class XfsPtrCodes
{
    public const ushort MediaPresent = 0, MediaNotPresent = 1, MediaJammed = 2, MediaNotSupported = 3, MediaUnknown = 4, MediaEntering = 5;
    public const ushort SupplyFull = 0, SupplyLow = 1, SupplyOut = 2, SupplyNotSupported = 3, SupplyUnknown = 4, SupplyJammed = 5;
}

internal static class XfsPinCodes
{
    public const ushort EncReady = 0, EncNotReady = 1, EncNotInitialized = 2, EncBusy = 3, EncUndefined = 4;
}

internal static class XfsSiuCodes
{
    public const ushort DoorNotAvailable = 0, DoorClosed = 1, DoorOpen = 2, DoorLocked = 3, DoorBolted = 4, DoorTampered = 5;
    public const ushort SensorNotAvailable = 0, SensorActive = 1, SensorClear = 2;
}

/// <summary>Array lengths and indexes inside the SIU status (WFS_SIU_*_SIZE and the index constants).</summary>
internal static class XfsSiuLayout
{
    public const int DoorsSize = 16;
    public const int IndicatorsSize = 16;
    public const int AuxiliariesSize = 16;
    public const int DoorCabinet = 0, DoorSafe = 1, DoorVandalShield = 2;
    public const int AuxOperatorSwitch = 0, AuxTamper = 1, AuxInternalTamper = 2, AuxSeismic = 3, AuxHeat = 4, AuxProximity = 5;
}

internal static class XfsPtrLayout
{
    public const int SupplySize = 16;
}
