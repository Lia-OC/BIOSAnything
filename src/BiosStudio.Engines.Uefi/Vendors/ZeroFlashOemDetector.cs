using System.Text;
using BiosStudio.Engines.Uefi.Ffs;

namespace BiosStudio.Engines.Uefi.Vendors;

/// <summary>
/// Detected zero-flash OEM hidden menu unlock mechanism (no SPI reflash required).
/// </summary>
public sealed class ZeroFlashOemMethod
{
    public string Vendor { get; init; } = "";
    public string MethodName { get; init; } = "";
    public int SectionOffset { get; init; } = -1;
    public int Offset { get; init; } = -1;
    public string Summary { get; init; } = "";
    public string Instructions { get; init; } = "";
}

/// <summary>
/// Detects zero-flash OEM hidden BIOS menu unlock vectors documented across BIOS modding communities:
///  - Lenovo Insyde <c>"cE!"</c> (UTF-16LE in <c>DebugPageDxe</c>/<c>H20FormBrowserDXE</c>)
///  - Fujitsu <c>FjSetupHiddenAdminPage</c> (<c>77D054D6-53C6-4215-B9C3-66637FCAB7CE</c>)
///  - AMI <c>AmiSetupFormSetVar</c> (<c>zedk</c> runtime variable unlock)
///  - AMD CBS / PBS USB form-browser zero-flash eligibility
/// </summary>
public static class ZeroFlashOemDetector
{
    private static readonly byte[] LenovoCeUtf16 = Encoding.Unicode.GetBytes("cE!");
    private static readonly byte[] FujitsuGuidBytes = UefiGuids.FujitsuHiddenAdminVarGuid.ToByteArray();
    private static readonly byte[] FujitsuNameAscii = Encoding.ASCII.GetBytes("FjSetupHiddenAdminPage");
    private static readonly byte[] FujitsuNameUtf16 = Encoding.Unicode.GetBytes("FjSetupHiddenAdminPage");
    private static readonly byte[] AmiFormSetVarAscii = Encoding.ASCII.GetBytes("AmiSetupFormSetVar");
    private static readonly byte[] AmiFormSetVarUtf16 = Encoding.Unicode.GetBytes("AmiSetupFormSetVar");
    private static readonly byte[] AmdCbsAscii = Encoding.ASCII.GetBytes("AmdCbsSetup");
    private static readonly byte[] AmdPbsAscii = Encoding.ASCII.GetBytes("AmdPbsSetup");
    private static readonly byte[] DebugPageHintAscii = Encoding.ASCII.GetBytes("DebugPage");
    private static readonly byte[] H2oBrowserHintAscii = Encoding.ASCII.GetBytes("FormBrowser");

    public static List<ZeroFlashOemMethod> Detect(UefiFirmwareImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return Detect(image.RawBytes, image.Walker);
    }

    public static List<ZeroFlashOemMethod> Detect(byte[] rom, FfWalker? walker = null)
    {
        ArgumentNullException.ThrowIfNull(rom);
        var found = new List<ZeroFlashOemMethod>();
        var seenMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ScanBuffer(byte[] buf, int secOff, string context)
        {
            // 1. Lenovo "cE!" UTF-16LE in DebugPageDxe / H20FormBrowserDXE / Insyde Setup
            if (!seenMethods.Contains("Lenovo-cE!"))
            {
                int off = buf.AsSpan().IndexOf(LenovoCeUtf16);
                if (off >= 0 && (context.Contains("Debug", StringComparison.OrdinalIgnoreCase)
                    || context.Contains("FormBrowser", StringComparison.OrdinalIgnoreCase)
                    || context.Contains("Insyde", StringComparison.OrdinalIgnoreCase)
                    || buf.AsSpan().IndexOf(DebugPageHintAscii) >= 0
                    || buf.AsSpan().IndexOf(H2oBrowserHintAscii) >= 0))
                {
                    seenMethods.Add("Lenovo-cE!");
                    found.Add(new ZeroFlashOemMethod
                    {
                        Vendor = "Lenovo (InsydeH2O)",
                        MethodName = "Lenovo \"cE!\" Hidden Debug/Advanced Unlock",
                        SectionOffset = secOff,
                        Offset = off,
                        Summary = $"Found UTF-16LE \"cE!\" signature at 0x{off:X} ({context}).",
                        Instructions = "Enter BIOS Setup, hold Fn + press hotkey sequence or set Debug/FormBrowser unlock key sequence (zero-flash).",
                    });
                }
            }

            // 2. Fujitsu FjSetupHiddenAdminPage (77D054D6-53C6-4215-B9C3-66637FCAB7CE)
            if (!seenMethods.Contains("Fujitsu-HiddenAdmin"))
            {
                int off = buf.AsSpan().IndexOf(FujitsuGuidBytes);
                if (off < 0) off = buf.AsSpan().IndexOf(FujitsuNameUtf16);
                if (off < 0) off = buf.AsSpan().IndexOf(FujitsuNameAscii);
                if (off >= 0)
                {
                    seenMethods.Add("Fujitsu-HiddenAdmin");
                    found.Add(new ZeroFlashOemMethod
                    {
                        Vendor = "Fujitsu",
                        MethodName = "Fujitsu FjSetupHiddenAdminPage NVRAM Variable",
                        SectionOffset = secOff,
                        Offset = off,
                        Summary = $"Found Fujitsu hidden admin page marker (GUID {UefiGuids.FujitsuHiddenAdminVarGuid}) at 0x{off:X} ({context}).",
                        Instructions = $"Create/set UEFI variable FjSetupHiddenAdminPage (GUID {UefiGuids.FujitsuHiddenAdminVarGuid}) = 0x01 via RU.efi or efivarfs.",
                    });
                }
            }

            // 3. AMI AmiSetupFormSetVar (zedk)
            if (!seenMethods.Contains("AMI-AmiSetupFormSetVar"))
            {
                int off = buf.AsSpan().IndexOf(AmiFormSetVarUtf16);
                if (off < 0) off = buf.AsSpan().IndexOf(AmiFormSetVarAscii);
                if (off >= 0)
                {
                    seenMethods.Add("AMI-AmiSetupFormSetVar");
                    found.Add(new ZeroFlashOemMethod
                    {
                        Vendor = "AMI Aptio V",
                        MethodName = "AmiSetupFormSetVar (zedk) FormSet Visibility Unlock",
                        SectionOffset = secOff,
                        Offset = off,
                        Summary = $"Found AmiSetupFormSetVar marker at 0x{off:X} ({context}).",
                        Instructions = "Use RU.efi / zedk to edit AmiSetupFormSetVar visibility flags in NVRAM without flashing SPI.",
                    });
                }
            }

            // 4. AMD CBS / PBS (USB form-browser eligibility)
            if (!seenMethods.Contains("AMD-FORM-BROWSER"))
            {
                int cbsOff = buf.AsSpan().IndexOf(AmdCbsAscii);
                int pbsOff = buf.AsSpan().IndexOf(AmdPbsAscii);
                if (cbsOff >= 0 || pbsOff >= 0)
                {
                    seenMethods.Add("AMD-FORM-BROWSER");
                    int at = cbsOff >= 0 ? cbsOff : pbsOff;
                    string which = cbsOff >= 0 && pbsOff >= 0 ? "AmdCbsSetup + AmdPbsSetup" : (cbsOff >= 0 ? "AmdCbsSetup" : "AmdPbsSetup");
                    found.Add(new ZeroFlashOemMethod
                    {
                        Vendor = "AMD (Ryzen / EPYC)",
                        MethodName = "AMD CBS/PBS Zero-Flash Form-Browser Eligibility",
                        SectionOffset = secOff,
                        Offset = at,
                        Summary = $"Detected {which} HII VarStore at 0x{at:X} ({context}) — eligible for zero-flash runtime form-browser menu access.",
                        Instructions = "Boot a universal UEFI form-browser USB tool (FAT32, Secure Boot disabled) to access hidden AMD CBS/PBS menus without flashing SPI.",
                    });
                }
            }
        }

        ScanBuffer(rom, -1, "raw ROM");

        if (walker != null)
        {
            foreach (var v in walker.Vols)
                foreach (var f in v.Files)
                    foreach (var s in f.Sections)
                    {
                        byte[]? dec = walker.EnsureDecoded(s);
                        if (dec == null || dec.Length == 0) continue;
                        string ctx = $"sec 0x{s.Off:X8}" + (string.IsNullOrEmpty(f.UiName) ? "" : $" [{f.UiName}]");
                        ScanBuffer(dec, s.Off, ctx);
                    }
        }

        return found;
    }
}
