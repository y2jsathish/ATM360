using Atm360.Devices;
using Atm360.Xfs.Core;

namespace Atm360.Xfs.Platform.Profiles;

/// <summary>Vendor facts that change how the platform behaves. Code, not configuration (Rule 2).</summary>
/// <param name="CardReaderPushesIdleEvents">False when the card reader sends no media events unless a command is pending (DN200V: field-proven). Callers then poll.</param>
/// <param name="SiuAuxTamperIsReliable">False when the SIU aux word at the tamper index is not a tamper alarm (DN200V: it mirrors the safe door).</param>
/// <param name="CdmIsAuthoritativeForSafeDoor">True when the CDM safeDoor word, not the SIU, tells the safe door state.</param>
/// <param name="CardReaderUsesVendorMediaCodes">True when the card reader media and retain-bin words use the vendor's codes, not the XFS ones (DN200V: media word 2 is Present, retain bin 2 is NotSupported).</param>
/// <param name="EventWindowTopLevel">True when the manager posts events only to a top-level window, not to a message-only window (DN200V: field-proven).</param>
public sealed record XfsCapabilityRules(bool CardReaderPushesIdleEvents, bool SiuAuxTamperIsReliable, bool CdmIsAuthoritativeForSafeDoor, bool EventWindowTopLevel = false, bool CardReaderUsesVendorMediaCodes = false)
{
    public static XfsCapabilityRules Default { get; } = new(true, true, false);
}

/// <summary>One manager version window as the vendor's manager is known to behave.</summary>
/// <param name="ManagerName">Free-text manager description as the manager reports it.</param>
/// <param name="SupportedRange">Range the manager reports supporting.</param>
/// <param name="StartUpEncoding">Encoding WFSStartUp accepted.</param>
/// <param name="OpenEncoding">Encoding WFSOpen accepted.</param>
/// <param name="Evidence">Where this was observed.</param>
public sealed record XfsVersionCompatibility(string ManagerName, XfsVersionRange SupportedRange, XfsVersionRange StartUpEncoding, XfsVersionRange OpenEncoding, string Evidence);

/// <summary>
/// A vendor profile (Rule 5): everything vendor-specific the shared platform needs, resolved once per machine. Business logic
/// asks the profile; it never tests the vendor name.
/// </summary>
public interface IXfsVendorProfile
{
    /// <summary>Stable id used in configuration and evidence (DN, NCR, Hyosung, GRG, OKI, Generic).</summary>
    string Id { get; }

    string DisplayName { get; }

    /// <summary>Selector for the status and event translators in ATM.Devices.Xfs.</summary>
    VendorType Vendor { get; }

    /// <summary>Case-insensitive fragments that identify the vendor in provider names, DLL names and file company strings.</summary>
    IReadOnlyList<string> DetectionTokens { get; }

    /// <summary>True when the behaviour of this profile was confirmed on real hardware. False means "documented defaults, to be certified".</summary>
    bool FieldVerified { get; }

    /// <summary>WFMSetTraceLevel-independent: how the manager posts events to the application window.</summary>
    XfsEventMessageMap EventMessages { get; }

    /// <summary>WFSOpen ranges, in the order they are tried.</summary>
    IReadOnlyList<XfsVersionRange> OpenVersionAttempts { get; }

    /// <summary>WFSStartUp ranges, in the order they are tried.</summary>
    IReadOnlyList<XfsVersionRange> StartUpVersionAttempts { get; }

    IReadOnlyList<XfsVersionCompatibility> Compatibility { get; }

    XfsCapabilityRules Capabilities { get; }
}
