using System.Security.Cryptography;
using System.Text;

namespace Meshstead.Protocol;

/// <summary>
/// Generates or reads shared random tokens in a directory mounted between quickstart containers
/// so default stacks never rely on hardcoded published credentials.
/// </summary>
public static class QuickstartTokenFile
{
    public const int MinLength = 32;

    public static string GetOrCreate(string directory, string fileName)
    {
        if (string.IsNullOrWhiteSpace(directory))
            throw new ArgumentException("Token directory is required.", nameof(directory));
        if (string.IsNullOrWhiteSpace(fileName)
            || fileName.Contains(Path.DirectorySeparatorChar)
            || fileName.Contains(Path.AltDirectorySeparatorChar)
            || fileName is "." or "..")
        {
            throw new ArgumentException("Token file name must be a single path segment.", nameof(fileName));
        }

        Directory.CreateDirectory(directory);
        var target = Path.Combine(directory, fileName);

        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (TryReadExisting(target, out var existing))
                return existing;

            var generated = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            try
            {
                var options = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

                // O_CREAT | O_EXCL guarantees only one container or thread creates the file.
                using var stream = new FileStream(target, options);
                var bytes = Encoding.UTF8.GetBytes(generated + "\n");
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
                return generated;
            }
            catch (IOException)
            {
                if (TryReadExisting(target, out existing))
                    return existing;
                Thread.Sleep(25);
            }
        }

        throw new InvalidOperationException($"Unable to read or initialize quickstart token file '{target}'.");
    }

    private static bool TryReadExisting(string path, out string token)
    {
        token = string.Empty;
        if (!File.Exists(path))
            return false;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var raw = reader.ReadToEnd();
            if (!raw.EndsWith('\n'))
                return false;

            var value = raw.Trim();
            if (value.Length >= MinLength)
            {
                token = value;
                return true;
            }
        }
        catch (IOException)
        {
            // Sibling container or thread is still finishing the exclusive write.
        }

        return false;
    }
}
