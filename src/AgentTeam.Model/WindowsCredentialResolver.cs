using System.Runtime.InteropServices;

namespace AgentTeam.Model;

/// <summary>
/// 从 Windows 凭据管理器读取通用凭据，CredentialRef 即目标名。
/// 只返回值，不写日志；非 Windows 或无匹配项返回 null，由调用方按“凭据缺失”处理。
/// </summary>
public sealed class WindowsCredentialResolver : ICredentialResolver
{
    private const int CredTypeGeneric = 1;

    public string? Resolve(string credentialRef)
    {
        if (string.IsNullOrWhiteSpace(credentialRef) || !OperatingSystem.IsWindows())
        {
            return null;
        }

        if (!CredRead(credentialRef, CredTypeGeneric, 0, out var handle))
        {
            return null;
        }

        try
        {
            var credential = Marshal.PtrToStructure<Credential>(handle);
            if (credential.CredentialBlob == IntPtr.Zero || credential.CredentialBlobSize <= 0)
            {
                return null;
            }

            return Marshal.PtrToStringUni(credential.CredentialBlob, credential.CredentialBlobSize / 2);
        }
        finally
        {
            CredFree(handle);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public long LastWritten;
        public int CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int reservedFlag, out IntPtr credentialPtr);

    [DllImport("advapi32.dll", EntryPoint = "CredFree", SetLastError = true)]
    private static extern void CredFree(IntPtr credentialPtr);
}
