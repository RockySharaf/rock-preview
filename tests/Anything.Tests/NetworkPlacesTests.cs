using Anything.Core;

namespace Anything.Tests;

/// <summary>Which paths can keep the window waiting: told from the path alone, the network is never asked.</summary>
public sealed class NetworkPlacesTests
{
    [Theory]
    [InlineData(@"\\nas\jobs\a.pdf")]
    [InlineData(@"\\nas\jobs")]
    [InlineData("//nas/jobs/a.pdf")]
    [InlineData(@"\\wsl.localhost\Ubuntu\home")]
    [InlineData(@"\\?\UNC\nas\jobs\a.pdf")]
    public void AShareIsOnTheNetwork(string path) => Assert.True(NetworkPlaces.IsOnNetwork(path));

    [Theory]
    [InlineData(@"C:\Users\a.pdf")]
    [InlineData("C:/Users/a.pdf")]
    [InlineData(@"\\?\C:\Users\a.pdf")]
    [InlineData("shell:Downloads")]
    [InlineData("::{f874310e-b6b7-47dc-bc84-b9e6b38f5903}")]
    [InlineData("")]
    public void AnythingElseIsNot(string path) => Assert.False(NetworkPlaces.IsOnNetwork(path));

    [Theory]
    [InlineData(@"\\nas\jobs", true)]
    [InlineData(@"\\nas", true)]
    [InlineData("shell:Downloads", true)] // may have been moved to a server
    [InlineData("SHELL:Personal", true)]
    [InlineData(@"C:\Users", false)]
    [InlineData("::{f874310e-b6b7-47dc-bc84-b9e6b38f5903}", false)] // Home
    [InlineData("Desktop", false)]
    [InlineData("", false)]
    public void OnlyWhatMayBeOnAnotherComputerIsWaitedFor(string place, bool wait) => Assert.Equal(wait, NetworkPlaces.MayKeepWaiting(place));

    [Theory]
    [InlineData(@"C:\Users")]
    [InlineData(@"\\nas\jobs")]
    [InlineData("Z")]
    [InlineData("")]
    public void NothingButARememberedDriveIsConnected(string place) => Assert.Equal(0, NetworkPlaces.Connect(place));

    [Theory]
    [InlineData(53)] // the network path was not found
    [InlineData(64)] // the network name is no longer available
    [InlineData(121)] // timed out
    [InlineData(1231)] // the network can't be reached
    [InlineData(unchecked((int)0x80070035))] // the first one, as COM says it
    public void AComputerThatIsOffWasNotReached(int error) => Assert.True(NetworkPlaces.NotReached(error));

    [Theory]
    [InlineData(0)]
    [InlineData(2)] // no such file
    [InlineData(3)] // no such folder
    [InlineData(5)] // not allowed
    [InlineData(67)] // no such share
    [InlineData(1326)] // wrong password
    [InlineData(unchecked((int)0x80070002))]
    [InlineData(unchecked((int)0x80070005))]
    [InlineData(unchecked((int)0x80004005))] // E_FAIL
    [InlineData(unchecked((int)0x80040035))] // 53, but not Windows' own
    public void OneThatSaysNoWas(int error) => Assert.False(NetworkPlaces.NotReached(error));
}
