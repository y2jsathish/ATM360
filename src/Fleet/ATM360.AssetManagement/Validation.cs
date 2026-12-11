using System.Text.RegularExpressions;

namespace Atm360.AssetManagement;

/// <summary>Input checks. Text is trimmed, length-limited and must not contain control characters. Nothing here is executed or rendered as markup by this library.</summary>
public static class AssetValidation
{
    public static string? CheckText(string? value, string name, int max, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return required ? $"{name} is required." : null;
        }

        if (value.Trim().Length > max)
        {
            return $"{name} must be {max} characters or fewer.";
        }

        return value.Any(char.IsControl) ? $"{name} must not contain control characters." : null;
    }

    public static string NormaliseSerial(string serial) => serial.Trim().ToUpperInvariant();

    public static string NormaliseTag(string tag) => tag.Trim().ToUpperInvariant();

    public static string NormaliseTerminalId(string id) => id.Trim();

    public static IReadOnlyList<string> Check(RegisterAssetRequest r, AssetOptions o)
    {
        var errors = new List<string>();
        void Add(string? e)
        {
            if (e is not null)
            {
                errors.Add(e);
            }
        }

        Add(CheckText(r.BankCode, "BankCode", 20, true));
        Add(CheckText(r.RegionCode, "RegionCode", 50, true));
        Add(CheckText(r.SiteCode, "SiteCode", 50, false));
        Add(CheckText(r.Model, "Model", 100, true));
        Add(CheckText(r.SerialNumber, "SerialNumber", 64, true));
        Add(CheckText(r.PurchaseOrder, "PurchaseOrder", 64, false));
        Add(CheckText(r.ServiceProvider, "ServiceProvider", 100, false));
        Add(CheckText(r.Notes, "Notes", 500, false));

        if (r.Vendor == FleetVendor.Unknown || !Enum.IsDefined(r.Vendor))
        {
            errors.Add("Vendor must be one of the supported vendors.");
        }

        if (!Enum.IsDefined(r.Ownership))
        {
            errors.Add("Ownership is not recognised.");
        }

        if (string.IsNullOrWhiteSpace(r.AssetTag) || !Regex.IsMatch(NormaliseTag(r.AssetTag), o.AssetTagPattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)))
        {
            errors.Add("AssetTag does not match the configured pattern.");
        }

        if (r.WarrantyEndUtc is { } w && r.ReceivedUtc is { } rec && w < rec)
        {
            errors.Add("WarrantyEndUtc must not be before ReceivedUtc.");
        }

        return errors;
    }
}
