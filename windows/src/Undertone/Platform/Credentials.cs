using System.Runtime.InteropServices;
using System.Text;

namespace Undertone.Desktop.Platform;

/// <summary>
/// API keys are kept in Windows Credential Manager (Control Panel, Credential
/// Manager, Windows Credentials), never in the settings file.
/// </summary>
internal static class Credentials
{
    public const string AnthropicKey = "Undertone/anthropic-api-key";
    public const string LocalKey = "Undertone/local-api-key";

    public static string? Read(string target)
    {
        if (!Native.CredRead(target, Native.CRED_TYPE_GENERIC, 0, out var pointer)) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Native.CREDENTIAL>(pointer);
            if (credential.CredentialBlobSize == 0) return null;
            var bytes = new byte[credential.CredentialBlobSize];
            Marshal.Copy(credential.CredentialBlob, bytes, 0, bytes.Length);
            var text = Encoding.Unicode.GetString(bytes);
            return text.Length == 0 ? null : text;
        }
        finally
        {
            Native.CredFree(pointer);
        }
    }

    /// <summary>Saves a secret; an empty one deletes it.</summary>
    public static void Write(string target, string? secret)
    {
        if (string.IsNullOrEmpty(secret))
        {
            Delete(target);
            return;
        }
        var bytes = Encoding.Unicode.GetBytes(secret);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        var name = Marshal.StringToHGlobalUni(target);
        var user = Marshal.StringToHGlobalUni(Environment.UserName);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var credential = new Native.CREDENTIAL
            {
                Type = Native.CRED_TYPE_GENERIC,
                TargetName = name,
                CredentialBlobSize = bytes.Length,
                CredentialBlob = blob,
                Persist = Native.CRED_PERSIST_LOCAL_MACHINE,
                UserName = user,
            };
            if (!Native.CredWrite(ref credential, 0))
            {
                throw new InvalidOperationException($"Windows did not save the key (error {Marshal.GetLastWin32Error()}).");
            }
        }
        finally
        {
            Marshal.FreeHGlobal(blob);
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(user);
        }
    }

    public static void Delete(string target) => Native.CredDelete(target, Native.CRED_TYPE_GENERIC, 0);
}
