using System.Runtime.InteropServices;
using Warehouse.Desktop.Storage;

namespace Warehouse.Tests;

public sealed class WindowsVaultTests
{
    // Opt in on the disposable Windows CI runner, not in somebody's regular credential store.
    [SecurityFixtureFact("WAREHOUSE_TEST_WINDOWS_VAULT")]
    public void ReadsGenericCredentialAndFailsClosedAfterDeletion()
    {
        Assert.True(OperatingSystem.IsWindows());
        var target = "warehouse-inventory/fixture/" + Guid.NewGuid().ToString("N");
        const string data = "тестовое значение";
        var blob = Marshal.StringToCoTaskMemUni(data);
        try
        {
            var c = new FixtureCredential { Type = 1, Target = target, User = "fixture",
                Size = (uint)(data.Length * 2), Blob = blob, Persist = 1 };
            Assert.True(CredWriteW(ref c, 0), "Cannot create isolated test credential.");
            try { Assert.Equal(data, OsSecrets.Read(target)); }
            finally { Assert.True(CredDeleteW(target, 1, 0)); }
            Assert.Throws<IOException>(() => OsSecrets.Read(target));
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(blob); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FixtureCredential
    {
        public uint Flags, Type;
        public string Target;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint Size;
        public IntPtr Blob;
        public uint Persist, Count;
        public IntPtr Attributes, Alias;
        public string User;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CredWriteW(ref FixtureCredential credential, uint flags);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);
}
