using System.Security.Cryptography;
using System.Text;

namespace DataDeveloper.Data.Ai;

/// <summary>
/// A file in the temporary folder that only the current user can read, deleted when disposed. On Windows the user's
/// temporary folder is already private to them; elsewhere the file is created with mode 0600, so it is never readable
/// by others, not even for a moment.
/// </summary>
public sealed class PrivateTemporaryFile : IDisposable
{
    private PrivateTemporaryFile(string path) => Path = path;

    public string Path { get; }

    public static PrivateTemporaryFile Create(string content, string? folder = null)
    {
        var path = System.IO.Path.Combine(
            folder ?? System.IO.Path.GetTempPath(),
            $"datadeveloper-{Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant()}.json");

        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

        using (var stream = new FileStream(path, options))
        {
            stream.Write(Encoding.UTF8.GetBytes(content));
        }

        return new PrivateTemporaryFile(path);
    }

    public void Dispose()
    {
        try
        {
            File.Delete(Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The token inside stops working when its endpoint is revoked, so a leftover file grants nothing.
        }
    }
}
