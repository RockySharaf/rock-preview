using System.Security.AccessControl;
using System.Security.Principal;
using Anything.Core;

namespace Anything.Tests;

/// <summary>
/// The folder an install for everyone goes into: only administrators may change what is in it, and a folder with somebody
/// else's files is refused, never changed.
/// </summary>
public sealed class SharedProgramFolderTests : IDisposable
{
    const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    const string Domain = "S-1-5-21-4444444444-5555555555-6666666666";
    static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    static readonly SecurityIdentifier Me = WindowsIdentity.GetCurrent().User!;

    readonly string _root = Path.Combine(AppContext.BaseDirectory, "SharedProgramFolderTests", Guid.NewGuid().ToString("N"));

    public SharedProgramFolderTests()
    {
        Directory.CreateDirectory(_root);
        // As a second drive is: whoever signs in may change what is there, whatever this PC's own drive says.
        var everybody = new DirectorySecurity();
        everybody.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var who in new[] { new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null), Administrators, Me })
            everybody.AddAccessRule(new FileSystemAccessRule(who, who == Me ? FileSystemRights.FullControl : FileSystemRights.Modify,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(_root).SetAccessControl(everybody);
    }

    public void Dispose()
    {
        // The protected folders are still this account's: their permissions back to the folder's above, then away.
        foreach (string dir in Directory.EnumerateDirectories(_root, "*", SearchOption.TopDirectoryOnly).ToList())
        {
            var inherit = new DirectorySecurity();
            inherit.SetAccessRuleProtection(isProtected: false, preserveInheritance: false);
            new DirectoryInfo(dir).SetAccessControl(inherit);
        }
        Directory.Delete(_root, recursive: true);
    }

    static bool OthersCanChange(string sddl)
    {
        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(sddl);
        return SharedProgramFolder.OthersCanChange(security, Administrators);
    }

    [Theory]
    // Program Files, as Windows sets it up
    [InlineData("O:" + TrustedInstaller + "D:PAI(A;;FA;;;" + TrustedInstaller + ")(A;CIIO;GA;;;" + TrustedInstaller + ")(A;;0x1301bf;;;SY)(A;OICIIO;GA;;;SY)" +
                "(A;;0x1301bf;;;BA)(A;OICIIO;GA;;;BA)(A;;0x1200a9;;;BU)(A;OICIIO;GXGR;;;BU)(A;OICIIO;GA;;;CO)(A;;0x1200a9;;;AC)(A;OICIIO;GXGR;;;AC)", false)]
    // a company's own folder: its administrators
    [InlineData("O:" + Domain + "-512D:P(A;OICI;FA;;;" + Domain + "-512)(A;OICI;FA;;;SY)(A;OICI;0x1200a9;;;BU)", false)]
    // reading, and changing dates and labels, isn't changing the program
    [InlineData("O:BAD:P(A;OICI;FA;;;BA)(A;OICI;0x1201b9;;;BU)", false)]
    // a folder on a second drive: anybody who signs in may change files
    [InlineData("O:BAD:AI(A;ID;FA;;;BA)(A;OICIIOID;GA;;;BA)(A;ID;0x1301bf;;;AU)(A;OICIIOID;SDGXGWGR;;;AU)(A;ID;0x1200a9;;;BU)", true)]
    // the folder itself is safe, but what is made in it isn't
    [InlineData("O:BAD:P(A;OICI;FA;;;BA)(A;;0x1200a9;;;BU)(A;OIIO;0x1301bf;;;BU)", true)]
    // only adding files, only deleting or renaming it, only changing its permissions or its owner
    [InlineData("O:BAD:P(A;OICI;FA;;;BA)(A;CI;DC;;;BU)", true)]
    [InlineData("O:BAD:P(A;OICI;FA;;;BA)(A;;SD;;;BU)", true)]
    [InlineData("O:BAD:P(A;OICI;FA;;;BA)(A;;WD;;;BU)", true)]
    [InlineData("O:BAD:P(A;OICI;FA;;;BA)(A;;WO;;;BU)", true)]
    [InlineData("O:BAD:P(A;OICI;FA;;;WD)", true)]
    // one named account, or the owner, who can always change the permissions
    [InlineData("O:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;" + Domain + "-1001)", true)]
    [InlineData("O:" + Domain + "-1001D:P(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)", true)]
    public void KnowsWhoCanChangeAFolder(string sddl, bool others) => Assert.Equal(others, OthersCanChange(sddl));

    [Fact]
    public void TheProtectionLetsOnlyAdministratorsChangeIt()
    {
        var security = SharedProgramFolder.OnlyAdministratorsChange(Administrators);
        Assert.False(SharedProgramFolder.OthersCanChange(security, Administrators));
        Assert.Equal("O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)",
            security.GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access));
    }

    [Theory]
    [InlineData("RockPreview.exe", true)]
    [InlineData("rockpreview.EXE.new", true)]
    [InlineData("RockPreview.exe.old", true)]
    [InlineData("RockPreview.exe.old12", true)]
    [InlineData("RockPreview-Setup.exe", true)]
    [InlineData("desktop.ini", true)]
    [InlineData("bcrypt.dll", false)] // a program loads DLLs from its own folder
    [InlineData("RockPreview.dll", false)]
    [InlineData("RockPreview.exe.older", false)]
    [InlineData("holiday.jpg", false)]
    public void KnowsItsOwnFiles(string name, bool ours) => Assert.Equal(ours, SharedProgramFolder.IsOurs(name));

    [Fact]
    public void KnowsProgramFiles()
    {
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        Assert.True(SharedProgramFolder.IsInProgramFiles(Path.Combine(programs, "Rock Preview")));
        Assert.True(SharedProgramFolder.IsInProgramFiles(programs.ToUpperInvariant() + @"\Tools\Rock Preview\"));
        Assert.False(SharedProgramFolder.IsInProgramFiles(programs)); // not the folder of a program
        Assert.False(SharedProgramFolder.IsInProgramFiles(programs + " (mine)\\Rock Preview"));
        Assert.False(SharedProgramFolder.IsInProgramFiles(Path.Combine(programs, @"..\Rock Preview")));
        Assert.False(SharedProgramFolder.IsInProgramFiles(@"D:\Rock Preview"));
    }

    /// <summary>With this account in the administrators' place and the test's own folder in the drive's.</summary>
    string? Problem(string folder, bool installedThere = false) => SharedProgramFolder.Problem(folder, installedThere, Me, _root);

    void Prepare(string folder, bool installedThere = false) => SharedProgramFolder.Prepare(folder, installedThere, Me, _root);

    [Fact]
    public void AFolderWithOtherFilesIsRefusedAndKeepsItsPermissions()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, "Apps")).FullName;
        File.WriteAllText(Path.Combine(folder, "RockPreview.exe"), "");
        File.WriteAllText(Path.Combine(folder, "somebody's.txt"), "");
        string before = Sddl(folder), refused = $"Other people can change {folder}. For everyone on this PC, choose a folder in Program Files.";
        Assert.Equal(refused, Problem(folder));
        Assert.Equal(refused, Assert.Throws<InvalidOperationException>(() => Prepare(folder)).Message);
        Assert.Equal(before, Sddl(folder));
        // Installed there already: the update goes on, and still changes nothing about the folder.
        Assert.Null(Problem(folder, installedThere: true));
        Prepare(folder, installedThere: true);
        Assert.Equal(before, Sddl(folder));
    }

    [Fact]
    public void AFolderInsideCountsAsSomebodyElses()
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, "Apps", "RockPreview.exe")).Parent!.FullName;
        Assert.NotNull(Problem(folder));
    }

    [Fact]
    public void AFolderUnderOneOthersCanRenameIsRefused()
    {
        // Renaming Apps, and making another Apps\Rock Preview, would put another program there, however protected this one is.
        string apps = Directory.CreateDirectory(Path.Combine(_root, "Apps")).FullName, folder = Path.Combine(apps, "Tools", "Rock Preview");
        Assert.StartsWith($"Other people can change {apps}.", Problem(folder));
        Assert.Throws<InvalidOperationException>(() => Prepare(folder));
        Assert.Empty(Directory.EnumerateFileSystemEntries(apps)); // nothing was made
        new DirectoryInfo(apps).SetAccessControl(SharedProgramFolder.OnlyAdministratorsChange(Me));
        Assert.Null(Problem(folder));
        Prepare(folder);
        AssertProtected(folder);
    }

    [Fact]
    public void ANewFolderIsMadeProtected()
    {
        string folder = Path.Combine(_root, "New", "Rock Preview");
        Assert.Null(Problem(folder));
        Prepare(folder);
        AssertProtected(folder);
        AssertProtected(Path.GetDirectoryName(folder)!); // and the one that was made for it
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFolderWithNothingButTheProgramBecomesProtected(bool installedThere)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_root, "Rock Preview")).FullName;
        string exe = Path.Combine(folder, "RockPreview.exe");
        File.WriteAllText(exe, "");
        Assert.True(SharedProgramFolder.OthersCanChange(new DirectoryInfo(folder).GetAccessControl(), Me));
        Prepare(folder, installedThere);
        AssertProtected(folder);
        Assert.False(SharedProgramFolder.OthersCanChange(new FileInfo(exe).GetAccessControl(), Me)); // what was in it too
    }

    [Fact]
    public void ALinkIsRefused()
    {
        string real = Directory.CreateDirectory(Path.Combine(_root, "real")).FullName, link = Path.Combine(_root, "link");
        new DirectoryInfo(real).SetAccessControl(SharedProgramFolder.OnlyAdministratorsChange(Me));
        Assert.Null(Problem(real));
        // A junction needs no rights to make: whoever may write in the folder it is in can point it somewhere else.
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"")
               { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!)
            p.WaitForExit(10_000);
        if (!Directory.Exists(link)) return; // not on this drive
        try
        {
            Assert.StartsWith("That folder is a link", Problem(link));
            Assert.StartsWith($"Other people can change {link}.", Problem(Path.Combine(link, "Rock Preview")));
            Assert.Throws<InvalidOperationException>(() => Prepare(link));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void ADriveItselfHasNoFolderAbove()
    {
        string drive = Path.GetPathRoot(AppContext.BaseDirectory)!;
        string? problem = SharedProgramFolder.Problem(drive, installedThere: false);
        Assert.True(problem is null || problem.StartsWith($"Other people can change {drive}."), problem);
    }

    [Fact]
    public void ProgramFilesIsFine()
    {
        // The real rule, with the real administrators; it only looks. Nothing is refused where setup puts it by itself.
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Rock Preview (not there)");
        Assert.Null(SharedProgramFolder.Problem(folder, installedThere: false));
    }

    static string Sddl(string folder) => new DirectoryInfo(folder).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Owner | AccessControlSections.Access);

    static void AssertProtected(string folder)
    {
        var security = new DirectoryInfo(folder).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        Assert.False(SharedProgramFolder.OthersCanChange(security, Me));
        Assert.Equal(3, security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Count);
    }
}
