using System.Buffers.Binary;

namespace BiosStudio.Engines.Uefi.Ffs;

/// <summary>
/// Canonical UEFI PI, compression, vendor setup, NVRAM, and driver GUIDs and signatures.
/// Raw byte arrays are stored in EFI little-endian wire order (matches ROM bytes directly).
/// </summary>
public static class UefiGuids
{
    public const uint FvSignature = 0x4856465F; // "_FVH"
    public const uint AmiNvarSignature = 0x5241564E; // "NVAR"
    public const uint AmdMcodeContainerMagic = 0x00414D44; // "DMA\0"

    // File System GUIDs
    public static readonly byte[] Ffs2GuidBytes = Convert.FromHexString("78E58C8C3D8A1C4F9935896185C32DD3");
    public static readonly byte[] Ffs3GuidBytes = Convert.FromHexString("7AC07354CB3DCA4DBD6F1E9689E7349A");
    public static readonly byte[] NvDataFvGuidBytes = Convert.FromHexString("8D2BF1FF96768B4CA9852747075B4F50");
    public static readonly byte[] VolumeTopFileGuidBytes = Convert.FromHexString("2E06A01B79C782458566336AE8F78F09");

    // GUID-defined compression / encapsulation sections
    public static readonly byte[] LzmaGuidBytes = Convert.FromHexString("98584EEE143959429D6EDC7BD79403CF");
    public static readonly byte[] LzmaHpGuidBytes = Convert.FromHexString("235ED80E53F23F41A03C901987B04397");
    public static readonly byte[] LzmaMsGuidBytes = Convert.FromHexString("EA2199BD91ED4A408B2FB4D724747C8C");
    public static readonly byte[] TianoGuidBytes = Convert.FromHexString("AD8012A31E48B64195E8127F4C984779");
    public static readonly byte[] LzmaF86GuidBytes = Convert.FromHexString("BDE62AD45213FB4B909ACA72A6EAE889");
    public static readonly byte[] AmdZlibGuidBytes = Convert.FromHexString("F53332CED62C874D91524A238BB6D1C4");
    public static readonly byte[] AmdZlib2GuidBytes = Convert.FromHexString("C0FA1E9960E26B41A4B83B153072B804");
    public static readonly byte[] BrotliGuidBytes = Convert.FromHexString("5020533DDA5CD04F879E0F7F630D5AFB");
    public static readonly byte[] GzipGuidBytes = Convert.FromHexString("E91F301D79BE534391C2D23BC959AE0C");
    public static readonly byte[] Crc32GuidBytes = Convert.FromHexString("B0CD1BFC317DAA49936AA4600D9DD083");

    // Vendor Setup & NVRAM GUIDs
    public static readonly Guid Ffs2Guid = new("8C8CE578-8A3D-4F1C-9935-896185C32DD3");
    public static readonly Guid Ffs3Guid = new("5473C07A-3DCB-4DCA-BD6F-1E9689E7349A");
    public static readonly Guid VolumeTopFileGuid = new("1BA0062E-C779-4582-8566-336AE8F78F09");

    public static readonly Guid AmiSetupFfsGuid = new("899407D7-99FE-43D8-9A21-79EC328CAC21");
    public static readonly Guid AmiSetupDataFfsGuid = new("FE612B72-203C-47B1-8560-A66D946EB371");
    public static readonly Guid AmiTseFfsGuid = new("B1DA0ADF-4F77-4070-A88E-BFFE1C60529A");
    public static readonly Guid AmiSetupVarGuid = new("EC87D643-EBA4-4BB5-A1E5-3F3E36B20DA9");
    public static readonly Guid AmiTseSetupVarGuid = new("C811FA38-42C8-4579-A9BB-60E94EDDFB34");
    public static readonly Guid AmiStdDefaultsGuid = new("4599D26F-1A11-49B8-B91F-858745CFF824");
    public static readonly Guid AmiNvramFfsGuid = new("CEF5B9A3-476D-497F-9FDC-E98143E0422C");
    public static readonly Guid AmiNvramBackupFfsGuid = new("00504624-8A59-4EEB-BD0F-6B36E96128E0");

    public static readonly Guid InsydeSetupUtilityGuid = new("FE3542FE-C1D3-4EF8-657C-8048606FF670");
    public static readonly Guid InsydeSetupUtilityAppGuid = new("3935B0A1-A182-4887-BC56-C5555B4A3832");
    public static readonly Guid InsydeSystemConfigGuid = new("A04A27F4-DF00-4D42-B552-39511302113D");
    public static readonly Guid EfiVariableStoreGuid = new("DDCF3616-3275-4164-98B6-FE85707FFE7D");
    public static readonly Guid EfiAuthVariableStoreGuid = new("AAF32C78-947B-439A-A180-2E144EC37792");

    public static readonly Guid NvmExpressDxeGuid = new("5BE3BDF4-53CF-46A3-A6A9-73C34A6E5EE3");
    public static readonly Guid AmiNvmeDxeGuid = new("634E8DB5-C432-43BE-A653-9CA2922CC458");
    public static readonly Guid PciBusDxeGuid = new("93B80004-9FB3-11D4-9A3A-0090273FC14D");
    public static readonly Guid AmiPciBusDxeGuid = new("3C1DE39F-D207-408A-AACC-731CFB7F1DD7");
    public static readonly Guid CsmCoreGuid = new("A062CF1F-8473-4AA3-8793-600BC4FFE9A8");
    public static readonly Guid ReBarStateVarGuid = new("A8261062-357B-4018-9F88-F549D964E29B");
    /// <summary>ReBarDxe module FFS GUID (xCuri0/ReBarUEFI ReBarDxe/buildffs.py) — NOT the ReBarState variable GUID.</summary>
    public static readonly Guid ReBarDxeModuleGuid = new("a8ee1777-a4f5-4345-9da4-13742084d31e");
    public static readonly Guid IntelMicrocodeFfsGuid = new("17088572-377F-44EF-8F4E-B09FFF46A070");

    // Wave 6 real-world mod GUIDs (ASUS ME Recovery / Personal Data, Xeon SocketIioConfig, Fujitsu hidden admin, AMI FormSet)
    public static readonly Guid AsusMeRecoveryFfsGuid = new("63F23E9D-5FDA-415E-9C2A-64C4E2A6ECE8");
    public static readonly Guid AsusPersonalDataFfsGuid = new("FD44820B-F1AB-41C0-AE4E-0C55556EB9BD");
    public static readonly Guid GigabyteBdrFfsGuid = new("56E14F88-234B-4C34-B204-299670447247");
    public static readonly Guid OemLogoFfsGuid = new("7BB28B99-61BB-11D5-9A5D-0090273FC14D");
    public static readonly Guid AmiLogoFfsGuid = new("91C222B1-903B-45B2-A848-11564E3818B2");
    public static readonly Guid SocketIioConfigGuid = new("DD84017E-7F52-48F9-B16E-50ED9E0DBE27");
    public static readonly byte[] SocketIioConfigGuidBytes = SocketIioConfigGuid.ToByteArray();
    /// <summary>Purley/Whitley (C621/C621A) SocketMemoryConfig VarStore GUID (PMEM 1LM/2LM/App Direct/ADR/RMT/SNC).</summary>
    public static readonly Guid SocketMemoryConfigGuid = new("98CF19ED-4109-4681-B79D-9196757C7824");
    /// <summary>Purley/Whitley (C621/C621A) SocketCommonRcConfig VarStore GUID (MMIOH Base/Size, MMCFG, Mirror Mode, UMA-Based Clustering).</summary>
    public static readonly Guid SocketCommonRcConfigGuid = new("4402CA38-808F-4279-BCEC-5BAF8D59092F");
    /// <summary>Xeon Scalable SocketMpLinkConfig VarStore GUID (SNC).</summary>
    public static readonly Guid SocketMpLinkConfigGuid = new("2B9B22DE-2AD4-4ABC-957D-5F18C504A05C");
    /// <summary>Xeon Scalable SocketPowerManagementConfig VarStore GUID (Uncore Freq Scaling / Uncore Freq).</summary>
    public static readonly Guid SocketPowerManagementConfigGuid = new("A1047342-BDBA-4DAE-A67A-40979B65C7F8");
    /// <summary>AM5 AMD Overclocking DXE module GUID (used to distinguish AM5 from AM4).</summary>
    public static readonly Guid Am5AodDxeGuid = new("442BA91E-B0A8-499F-94F7-2E922C9AAE0D");
    /// <summary>AM5 AMD Overclocking AodSmm module GUID (no HII; presence marker).</summary>
    public static readonly Guid Am5AodSmmGuid = new("B54299AD-B521-4BB8-A361-689249FE72B9");
    /// <summary>AMD CBS HII module (CbsSetupDxeSSP / CbsSetupDxeZP/RN/RV) GUID.</summary>
    public static readonly Guid AmdCbsSetupDxeGuid = new("8E38A88A-C267-4131-A8CD-C0BC80A24CB5");
    /// <summary>AMD PBS HII module (AmdPbsSetupDxe) GUID.</summary>
    public static readonly Guid AmdPbsSetupDxeGuid = new("BBB77CB9-762D-436C-AC40-8EE4901C3446");
    /// <summary>AM4/HEDT AMD Overclocking HII provider GUIDs (AodSetupDxe copies).</summary>
    public static readonly Guid Am4AodSetupDxeGuid1 = new("07D279A1-34E4-4168-993B-178B3ACC68EF");
    public static readonly Guid Am4AodSetupDxeGuid2 = new("55538D1E-B4C5-4BD5-B594-9B5BA9774F1E");
    public static readonly Guid Am4AodSetupDxeGuid3 = new("A2702A3C-62FD-402D-B8C3-1D18F6C6FDE5");
    /// <summary>AMD AOD_SETUP VarStore GUID (AM4 AodSetupDxe / AM5 AodDxe, same GUID across generations).</summary>
    public static readonly Guid AmdAodSetupVarGuid = new("5ED15DC0-EDEF-4161-9151-6014C4CC630C");
    /// <summary>AMD CBS VarStore GUID (3a997502…, vsid 0x5000).</summary>
    public static readonly Guid AmdCbsVarGuid = new("3A997502-647A-4C82-998E-52EF9486A247");
    /// <summary>AMD PBS VarStore GUID (a339d746…).</summary>
    public static readonly Guid AmdPbsVarGuid = new("A339D746-F678-49B3-9FC7-54CE0F9DF226");
    /// <summary>ASUS OCMR_SETTINGS VarStore GUID (a3a3b874…, AM5 vendor Setup copies).</summary>
    public static readonly Guid OcmrSettingsVarGuid = new("A3A3B874-7636-4182-BA1E-F52C584494E3");
    /// <summary>Server (Purley/C621) HII split: SocketSetup module holding CPU/socket forms.</summary>
    public static readonly Guid SocketSetupGuid = new("6B6FD380-2C55-42C6-98BF-CBBC5A9AA666");
    public static readonly byte[] SocketSetupGuidBytes = SocketSetupGuid.ToByteArray();
    /// <summary>Server (Purley/C621) HII split: IntelSetup module holding Server ME / PCH SATA forms.</summary>
    public static readonly Guid IntelSetupGuid = new("ABBCE13D-E25A-4D9F-A1F9-2F7710786892");
    public static readonly byte[] IntelSetupGuidBytes = IntelSetupGuid.ToByteArray();
    public static readonly Guid FujitsuHiddenAdminVarGuid = new("77D054D6-53C6-4215-B9C3-66637FCAB7CE");
    public static readonly Guid AmiSetupFormSetGuid = new("7B59104A-C00D-4158-87FF-F04D6396A915");

    // Prefix tokens (matching v1 heuristics across vendor variants)
    public const string AmiSetupGuidPrefix = "899407D7";
    public const string AmiSetupDataGuidPrefix = "FE612B72";
    public const string AmiTseGuidPrefix = "B1DA0ADF";
    public const string InsydeSetupGuidPrefix = "FE3542FE";
    public const string VolumeTopFileGuidPrefix = "1BA0062E";

    public static readonly int[] Align1 = { 0, 4, 7, 9, 10, 12, 15, 16 };
    public static readonly int[] Align2 = { 17, 18, 19, 20, 21, 22, 23, 24 };

    private static readonly Dictionary<byte, string> FileTypeNames = new()
    {
        { 0x01, "RAW" }, { 0x02, "FREEFORM" }, { 0x03, "SECURITY_CORE" }, { 0x04, "PEI_CORE" },
        { 0x05, "DXE_CORE" }, { 0x06, "PEIM" }, { 0x07, "DRIVER" }, { 0x08, "COMBINED_PEIM_DRIVER" },
        { 0x09, "APPLICATION" }, { 0x0A, "SMM" }, { 0x0B, "FV_IMAGE" }, { 0x0C, "COMBINED_SMM_DXE" },
        { 0x0D, "SMM_CORE" }, { 0x0E, "MM_STANDALONE" }, { 0x0F, "MM_CORE_STANDALONE" },
        { 0xF0, "FFS_PAD" }, { 0xFE, "PAD" },
    };

    private static readonly Dictionary<byte, string> SectionTypeNames = new()
    {
        { 0x01, "COMPRESSION" }, { 0x02, "GUID_DEFINED" }, { 0x03, "DISPOSABLE" },
        { 0x10, "PE32" }, { 0x11, "PIC" }, { 0x12, "TE" }, { 0x13, "DXE_DEPEX" },
        { 0x14, "VERSION" }, { 0x15, "USER_INTERFACE" }, { 0x16, "COMPATIBILITY16" },
        { 0x17, "FV_IMAGE" }, { 0x18, "FREEFORM_SUBTYPE_GUID" }, { 0x19, "RAW" },
        { 0x1B, "PEI_DEPEX" }, { 0x1C, "SMM_DEPEX" },
    };

    public static int Align8(int x) => (x + 7) & ~7;
    public static int Align4(int x) => (x + 3) & ~3;

    public static string FileTypeName(byte t) => FileTypeNames.TryGetValue(t, out var s) ? s : $"?{t:X2}";
    public static string SectionTypeName(byte t) => SectionTypeNames.TryGetValue(t, out var s) ? s : $"?{t:X2}";

    public static string FormatGuid(ReadOnlySpan<byte> data, int offset)
    {
        uint a = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(offset, 4));
        ushort b = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 4, 2));
        ushort c = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(offset + 6, 2));
        return string.Format(
            "{0:X8}-{1:X4}-{2:X4}-{3:X2}{4:X2}-{5:X2}{6:X2}{7:X2}{8:X2}{9:X2}{10:X2}",
            a, b, c,
            data[offset + 8], data[offset + 9],
            data[offset + 10], data[offset + 11], data[offset + 12], data[offset + 13], data[offset + 14], data[offset + 15]);
    }

    public static Guid ReadGuid(ReadOnlySpan<byte> data, int offset) =>
        new(data.Slice(offset, 16));

    public static bool GuidEquals(ReadOnlySpan<byte> data, int offset, ReadOnlySpan<byte> guidBytes)
    {
        if (offset < 0 || offset + 16 > data.Length) return false;
        return data.Slice(offset, 16).SequenceEqual(guidBytes);
    }

    public static bool IsLzmaGuided(ReadOnlySpan<byte> data, int guidOffset) =>
        GuidEquals(data, guidOffset, LzmaGuidBytes)
        || GuidEquals(data, guidOffset, LzmaHpGuidBytes)
        || GuidEquals(data, guidOffset, LzmaMsGuidBytes);

    public static bool IsAmdZlibGuided(ReadOnlySpan<byte> data, int guidOffset) =>
        GuidEquals(data, guidOffset, AmdZlibGuidBytes)
        || GuidEquals(data, guidOffset, AmdZlib2GuidBytes);
}
