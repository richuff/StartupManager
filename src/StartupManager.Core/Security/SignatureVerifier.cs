using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace StartupManager.Core.Security;

public enum SignatureStatus
{
    Valid,
    Unsigned,
    Invalid,
    Unavailable,
}

public sealed class SignatureInfo
{
    public SignatureStatus Status { get; init; }
    public string? Publisher { get; init; }
    public string? Subject { get; init; }
    public string? Error { get; init; }
}

/// <summary>
/// Authenticode verification via WinVerifyTrust. Catalog-signed binaries may report
/// "unsigned" for the embedded-certificate publisher, which is expected.
/// </summary>
public static class SignatureVerifier
{
    private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 =
        new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    public static SignatureInfo Verify(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new SignatureInfo { Status = SignatureStatus.Unavailable, Error = "文件不存在" };

        string? publisher = null;
        string? subject = null;
        try
        {
#pragma warning disable SYSLIB0057 // loading the signer from a PE has no replacement API
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(filePath));
#pragma warning restore SYSLIB0057
            publisher = cert.GetNameInfo(X509NameType.SimpleName, forIssuer: false);
            subject = cert.Subject;
        }
        catch
        {
            // Unsigned or catalog-signed: there is no embedded certificate.
        }

        try
        {
            var status = VerifyTrust(filePath);
            return new SignatureInfo
            {
                Status = status,
                Publisher = publisher,
                Subject = subject,
                Error = status switch
                {
                    SignatureStatus.Valid => null,
                    SignatureStatus.Unsigned => "未检测到嵌入式签名（系统文件可能使用目录签名）",
                    _ => "签名无效或证书不受信任",
                },
            };
        }
        catch (Exception ex)
        {
            return new SignatureInfo
            {
                Status = SignatureStatus.Unavailable,
                Publisher = publisher,
                Subject = subject,
                Error = ex.Message,
            };
        }
    }

    private static SignatureStatus VerifyTrust(string filePath)
    {
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = filePath,
        };

        var fileInfoPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        var dataPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_DATA>());

        try
        {
            Marshal.StructureToPtr(fileInfo, fileInfoPtr, false);

            var data = new WINTRUST_DATA
            {
                cbStruct = Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2,          // WTD_UI_NONE
                fdwRevocationChecks = 0, // WTD_REVOKE_NONE
                dwUnionChoice = 1,       // WTD_CHOICE_FILE
                pFile = fileInfoPtr,
                dwStateAction = 1,       // WTD_STATEACTION_VERIFY
                dwProvFlags = 0x10 | 0x1000, // no revocation check, cache-only URL retrieval
            };
            Marshal.StructureToPtr(data, dataPtr, false);

            var action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
            var result = WinVerifyTrust(IntPtr.Zero, ref action, dataPtr);

            // Release WinVerifyTrust's state data.
            data.dwStateAction = 2; // WTD_STATEACTION_CLOSE
            Marshal.StructureToPtr(data, dataPtr, false);
            _ = WinVerifyTrust(IntPtr.Zero, ref action, dataPtr);

            return result switch
            {
                0 => SignatureStatus.Valid,
                unchecked((int)0x800B0100) => SignatureStatus.Unsigned, // TRUST_E_NOSIGNATURE
                unchecked((int)0x800B0003) => SignatureStatus.Unsigned, // TRUST_E_SUBJECT_FORM_UNKNOWN
                unchecked((int)0x800B0001) => SignatureStatus.Unsigned, // TRUST_E_PROVIDER_UNKNOWN
                _ => SignatureStatus.Invalid,
            };
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_DATA>(dataPtr);
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(fileInfoPtr);
            Marshal.FreeHGlobal(dataPtr);
            Marshal.FreeHGlobal(fileInfoPtr);
        }
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, IntPtr pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public int cbStruct;
        public string pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_DATA
    {
        public int cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public int dwUIChoice;
        public int fdwRevocationChecks;
        public int dwUnionChoice;
        public IntPtr pFile;
        public int dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public int dwProvFlags;
        public int dwUIContext;
        public IntPtr pSignatureSettings;
    }
}