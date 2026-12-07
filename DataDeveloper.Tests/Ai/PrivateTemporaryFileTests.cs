using DataDeveloper.Data.Ai;
using Xunit;

namespace DataDeveloper.Tests.Ai;

public class PrivateTemporaryFileTests
{
    [Fact]
    public void File_IsReadableOnlyByTheUserAndRemovedWhenDisposed()
    {
        string path;
        using (var file = PrivateTemporaryFile.Create("""{"a":1}"""))
        {
            path = file.Path;
            Assert.Equal("""{"a":1}""", File.ReadAllText(path));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void EachFile_HasItsOwnName()
    {
        using var first = PrivateTemporaryFile.Create("1");
        using var second = PrivateTemporaryFile.Create("2");

        Assert.NotEqual(first.Path, second.Path);
    }
}
