using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Warehouse.Desktop.Storage;

// Generic Windows credentials and Linux Secret Service are scoped to the signed-in OS user.
internal static class OsSecrets
{
    public static string Read(string target)
    {
        if (OperatingSystem.IsWindows()) return ReadWindows(target);
        if (!OperatingSystem.IsLinux()) throw Missing();
        return ReadLinux(target);
    }

    private static string ReadLinux(string target)
    {
        var info = new ProcessStartInfo("/usr/bin/secret-tool")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true
        };
        foreach (var arg in new[] { "lookup", "application", "warehouse-inventory", "target", target })
            info.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(info) ?? throw Missing();
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                process.Kill(entireProcessTree: true);
                throw Missing();
            }
            errors.GetAwaiter().GetResult(); // Never forward diagnostics or secrets.
            var result = output.GetAwaiter().GetResult();
            // secret-tool writes exact secret bytes when stdout is a pipe.
            return process.ExitCode == 0 && result.Length > 0 ? result : throw Missing();
        }
        catch (Win32Exception) { throw Missing(); }
    }

    private static IOException Missing() => new("Секрет недоступен в хранилище ОС.");

    private static string ReadWindows(string target)
    {
        if (!CredRead(target, 1, 0, out var pointer)) throw Missing();
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            if (credential.Blob == IntPtr.Zero || credential.BlobSize == 0 || credential.BlobSize % 2 != 0)
                throw Missing();
            return Marshal.PtrToStringUni(credential.Blob, checked((int)credential.BlobSize / 2))!;
        }
        finally { CredFree(pointer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Credential
    {
        public uint Flags, Type;
        public IntPtr TargetName, Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint BlobSize;
        public IntPtr Blob;
        public uint Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias, UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern void CredFree(IntPtr credential);
}
