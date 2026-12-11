using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace ReplicatorShared.Data.Tests;

public sealed class BackupFolderPathsExpanderTests : IDisposable
{
    private readonly Mock<ILogger> _logger = new();
    private readonly string _root;

    public BackupFolderPathsExpanderTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "BackupFolderPathsExpanderTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(_root, "1WorkDotnet"));
        Directory.CreateDirectory(Path.Combine(_root, "1WorkPackages"));
        Directory.CreateDirectory(Path.Combine(_root, "1Work"));
        Directory.CreateDirectory(Path.Combine(_root, "Other"));
        _logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
    }

    [Fact]
    public void Expand_PathWithoutPattern_ReturnedAsIs()
    {
        // Arrange
        string other = Path.Combine(_root, "Other");
        string missing = Path.Combine(_root, "Missing");

        // Act
        Dictionary<string, string> result = Expand(new Dictionary<string, string> { ["O"] = other, ["M"] = missing });

        // Assert
        Assert.Equal(new Dictionary<string, string> { ["O"] = other, ["M"] = missing }, result);
        VerifyNoWarnings();
    }

    [Fact]
    public void Expand_PatternInLastPart_ReturnsMatchingFoldersInNameOrder()
    {
        // Act
        Dictionary<string, string> result =
            Expand(new Dictionary<string, string> { ["W"] = Path.Combine(_root, "1Work*") });

        // Assert
        Assert.Equal(["W1Work", "W1WorkDotnet", "W1WorkPackages"], result.Keys);
        Assert.Equal(
        [
            Path.Combine(_root, "1Work"), Path.Combine(_root, "1WorkDotnet"), Path.Combine(_root, "1WorkPackages")
        ], result.Values);
        VerifyNoWarnings();
    }

    [Fact]
    public void Expand_QuestionMarkPattern_MatchesSingleCharacter()
    {
        // Arrange
        Directory.CreateDirectory(Path.Combine(_root, "A1"));
        Directory.CreateDirectory(Path.Combine(_root, "A22"));

        // Act
        Dictionary<string, string> result = Expand(new Dictionary<string, string> { ["X"] = Path.Combine(_root, "A?") });

        // Assert
        Assert.Equal(new Dictionary<string, string> { ["XA1"] = Path.Combine(_root, "A1") }, result);
    }

    [Fact]
    public void Expand_PatternWithoutMatches_ReturnsEmptyAndWarns()
    {
        // Arrange
        string pattern = Path.Combine(_root, "None*");

        // Act
        Dictionary<string, string> result = Expand(new Dictionary<string, string> { ["N"] = pattern });

        // Assert
        Assert.Empty(result);
        VerifyWarning($"No folders match backup folder pattern {pattern}");
    }

    [Fact]
    public void Expand_PatternInParentPart_IsSkippedWithWarning()
    {
        // Arrange
        string pattern = Path.Combine(_root, "1Work*", "Sub");

        // Act
        Dictionary<string, string> result = Expand(new Dictionary<string, string> { ["P"] = pattern });

        // Assert
        Assert.Empty(result);
        VerifyWarning(
            $"Backup folder pattern {pattern} is not valid: wildcards are allowed only in the last part of the path");
    }

    [Fact]
    public void Expand_PatternWithoutParent_IsSkippedWithWarning()
    {
        // Act
        Dictionary<string, string> result = Expand(new Dictionary<string, string> { ["S"] = "*" });

        // Assert
        Assert.Empty(result);
        VerifyWarning("Backup folder pattern * is not valid: wildcards are allowed only in the last part of the path");
    }

    [Fact]
    public void Expand_PatternWithMissingParent_IsSkippedWithWarning()
    {
        // Arrange
        string parent = Path.Combine(_root, "Missing");
        string pattern = Path.Combine(parent, "1Work*");

        // Act
        Dictionary<string, string> result = Expand(new Dictionary<string, string> { ["P"] = pattern });

        // Assert
        Assert.Empty(result);
        VerifyWarning($"Folder {parent} of backup folder pattern {pattern} does not exist");
    }

    [Fact]
    public void Expand_FolderListedExplicitlyAndByPattern_IncludedOnceWithExplicitMask()
    {
        // Arrange
        string work = Path.Combine(_root, "1Work");

        // Act
        Dictionary<string, string> result =
            Expand(new Dictionary<string, string> { ["W"] = Path.Combine(_root, "1Work*"), ["Main"] = work });

        // Assert
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["Main"] = work,
                ["W1WorkDotnet"] = Path.Combine(_root, "1WorkDotnet"),
                ["W1WorkPackages"] = Path.Combine(_root, "1WorkPackages")
            }, result);
        VerifyNoWarnings();
    }

    [Fact]
    public void Expand_OnWindows_ComparesPathsIgnoringCase()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        // Arrange
        string work = Path.Combine(_root, "1WORK");

        // Act
        Dictionary<string, string> result =
            Expand(new Dictionary<string, string> { ["W"] = Path.Combine(_root, "1Work*"), ["Main"] = work });

        // Assert
        Assert.Equal(["Main", "W1WorkDotnet", "W1WorkPackages"], result.Keys);
    }

    [Fact]
    public void Expand_MaskAlreadyUsed_FolderIsSkippedWithWarning()
    {
        // Arrange
        string other = Path.Combine(_root, "Other");
        string dotnet = Path.Combine(_root, "1WorkDotnet");

        // Act
        Dictionary<string, string> result = Expand(new Dictionary<string, string>
        {
            ["W1WorkDotnet"] = other, ["W"] = Path.Combine(_root, "1Work*")
        });

        // Assert
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["W1WorkDotnet"] = other,
                ["W1Work"] = Path.Combine(_root, "1Work"),
                ["W1WorkPackages"] = Path.Combine(_root, "1WorkPackages")
            }, result);
        VerifyWarning($"Folder {dotnet} skipped: mask W1WorkDotnet is already used by {other}");
    }

    private Dictionary<string, string> Expand(Dictionary<string, string> backupFolderPaths)
    {
        return BackupFolderPathsExpander.Expand(backupFolderPaths, false, _logger.Object);
    }

    private void VerifyWarning(string message)
    {
        //Log is only matched here by Moq, nothing is logged
#pragma warning disable CA1873
        _logger.Verify(
            l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state!.ToString() == message), It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
#pragma warning restore CA1873
    }

    private void VerifyNoWarnings()
    {
        //Log is only matched here by Moq, nothing is logged
#pragma warning disable CA1873
        _logger.Verify(
            l => l.Log(LogLevel.Warning, It.IsAny<EventId>(), It.IsAny<It.IsAnyType>(), It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Never);
#pragma warning restore CA1873
    }
}
