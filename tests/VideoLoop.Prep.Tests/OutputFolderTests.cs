using VideoLoop.Prep;
using Xunit;

namespace VideoLoop.Prep.Tests;

public class OutputFolderTests
{
    [Fact]
    public void MissingFoldersAreCreated()
    {
        string root = Path.Combine(Path.GetTempPath(), "videoloop-prep-" + Guid.NewGuid().ToString("N"));
        try
        {
            string outPath = Path.Combine(root, "out", "nested", "loop.mkv");

            string? folder = Program.EnsureOutputFolder(outPath);

            Assert.Equal(Path.Combine(root, "out", "nested"), folder);
            Assert.True(Directory.Exists(folder));
            Assert.False(File.Exists(outPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public void ExistingFolderIsLeftAlone()
    {
        string folder = Path.GetTempPath();

        string? result = Program.EnsureOutputFolder(Path.Combine(folder, "loop.mkv"));

        Assert.Equal(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar), result);
    }

    [Fact]
    public void BareFileNameUsesTheCurrentFolder()
    {
        string? result = Program.EnsureOutputFolder("loop.mkv");

        Assert.Equal(Directory.GetCurrentDirectory(), result);
    }
}
