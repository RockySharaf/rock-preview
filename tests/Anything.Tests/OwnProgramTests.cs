using Anything.Core;

namespace Anything.Tests;

/// <summary>A running setup's own file: held while it copies itself, and known from another file put under its name.</summary>
public sealed class OwnProgramTests : IDisposable
{
    readonly string _dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "OwnProgramTests", Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void TheRunningProgramIsHeld()
    {
        using var held = OwnProgram.Hold();
        using (OwnProgram.Hold()) { } // the service is installed while the setup holds itself already
        Assert.Throws<IOException>(() => new FileStream(Environment.ProcessPath!, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete).Dispose());
    }

    [Fact]
    public void AnotherFileIsNotTheRunningProgram()
    {
        using (var own = OwnProgram.Open(Environment.ProcessPath!)) Assert.True(OwnProgram.IsRunning(own.SafeFileHandle));
        // The very same program, copied: every byte is alike, and still it isn't the one that runs.
        string copy = Path.Combine(_dir, "copy.exe");
        File.Copy(Environment.ProcessPath!, copy);
        using var other = OwnProgram.Open(copy);
        Assert.False(OwnProgram.IsRunning(other.SafeFileHandle));
    }

    [Fact]
    public void AHeldFileCannotBeReplacedOrRenamed()
    {
        string exe = Path.Combine(_dir, "setup.exe"), other = Path.Combine(_dir, "other.exe");
        File.WriteAllText(exe, "checked");
        File.WriteAllText(other, "swapped");
        using (OwnProgram.Open(exe))
        {
            Assert.ThrowsAny<IOException>(() => File.Move(exe, exe + ".was"));
            Assert.Throws<UnauthorizedAccessException>(() => File.Move(other, exe, overwrite: true));
            Assert.ThrowsAny<IOException>(() => File.WriteAllText(exe, "swapped"));
            Assert.ThrowsAny<IOException>(() => Directory.Move(_dir, _dir + "2"));
            string copy = Path.Combine(_dir, "copy.exe"); // copying it goes on
            File.Copy(exe, copy);
            Assert.Equal("checked", File.ReadAllText(copy));
        }
        File.Move(other, exe, overwrite: true);
    }

    [Fact]
    public void AFileOpenForChangingIsWaitedFor()
    {
        string exe = Path.Combine(_dir, "setup.exe");
        var writer = new FileStream(exe, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        Assert.ThrowsAny<IOException>(() => OwnProgram.Open(exe, attempts: 2, sleep: () => { }).Dispose());
        OwnProgram.Open(exe, attempts: 3, sleep: writer.Dispose).Dispose(); // free by the second try
    }
}
