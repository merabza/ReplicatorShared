using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Moq;
using ParametersManagement.LibFileParameters.Models;
using ReplicatorShared.Data.StepCommands;
using ReplicatorShared.Data.StepParameters;
using ReplicatorShared.Data.Steps;
using SystemTools.BackgroundTasks;
using SystemTools.SystemToolsShared;
using Xunit;

namespace ReplicatorShared.Data.Tests.StepCommands;

public sealed class FilesBackupStepCommandTests : IDisposable
{
    private const string MaskName = "Pc_";
    private const string DateMask = "yyyyMMddHHmmss";
    private const string ArchiveExtension = ".zip";
    private const string ArchivingTempExtension = ".go!";
    private const int ProcLineId = 1;

    private static readonly SmartSchema KeepAllSchema = new()
    {
        LastPreserveCount = 1000,
        Details = [new SmartSchemaDetail { PeriodType = EPeriodType.Day, PreserveCount = 1000 }]
    };

    private static readonly SmartSchema KeepLatestSchema = new()
    {
        LastPreserveCount = 1, Details = [new SmartSchemaDetail { PeriodType = EPeriodType.Day, PreserveCount = 1 }]
    };

    private readonly Dictionary<string, string> _backupFolderPaths = [];
    private readonly List<string> _excludes = [];
    private readonly string _localPath;
    private readonly Mock<ILogger> _logger = new();
    private readonly ProcessManager _processManager;
    private readonly string _rootFolder;
    private readonly string _sourceFolder;
    private readonly string _uploadFolder;

    private ArchiverData _archiverData = new() { Type = EArchiveType.ZipClass, FileExtension = ArchiveExtension };
    private bool _backupSeparately;
    private TimeSpan _holeEndTime = new(23, 59, 59);
    private SmartSchema _localSmartSchema = KeepAllSchema;
    private string? _uploadFileStoragePath;

    public FilesBackupStepCommandTests()
    {
        _rootFolder = Directory.CreateTempSubdirectory("FilesBackupStepCommandTests_").FullName;
        _sourceFolder = Directory.CreateDirectory(Path.Combine(_rootFolder, "source")).FullName;
        _localPath = Path.Combine(_rootFolder, "local");
        _uploadFolder = Directory.CreateDirectory(Path.Combine(_rootFolder, "upload")).FullName;
        _uploadFileStoragePath = _uploadFolder;
        _logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        _processManager = new ProcessManager(_logger.Object);
    }

    public void Dispose()
    {
        _processManager.Dispose();
        Directory.Delete(_rootFolder, true);
    }

    // ---------- Local folder ----------

    [Fact]
    public async Task Run_WhenLocalFolderDoesNotExist_CreatesItAndArchives()
    {
        // Arrange
        AddSourceFolder("A", "a.txt");
        FilesBackupStepCommand sut = CreateSut();
        Directory.Delete(_localPath);

        // Act
        bool result = await sut.Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Single(GetArchives(MaskName));
        VerifyLogged(LogLevel.Information, $"Creating local folder {_localPath}", Times.Once());
    }

    [Fact]
    public async Task Run_WhenLocalFolderExists_DoesNotLogItsCreation()
    {
        // Arrange
        Directory.CreateDirectory(_localPath);
        AddSourceFolder("A", "a.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        VerifyLogged(LogLevel.Information, $"Creating local folder {_localPath}", Times.Never());
        VerifyLogged(LogLevel.Information, "Files Backup Started...", Times.Once());
        VerifyLogged(LogLevel.Information, "Checking parameters...", Times.Once());
    }

    [Fact]
    public async Task Run_WhenArchiverExtensionHasNoDot_AddsDotToArchiveName()
    {
        // Arrange
        _archiverData = new ArchiverData { Type = EArchiveType.ZipClass, FileExtension = "zip" };
        AddSourceFolder("A", "a.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Single(GetArchives(MaskName));
    }

    // ---------- Archive contents ----------

    [Fact]
    public async Task Run_WhenNotSeparately_ArchivesAllFoldersIntoOneArchive()
    {
        // Arrange
        AddSourceFolder("A", "a.txt");
        AddSourceFolder("B", "b.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal(["a.txt", "b.txt"], GetArchivedFileNames(Assert.Single(GetAllArchives())));
    }

    [Fact]
    public async Task Run_WhenSeparately_CreatesArchivePerFolderNamedByMask()
    {
        // Arrange
        _backupSeparately = true;
        AddSourceFolder("A", "a.txt");
        AddSourceFolder("B", "b.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal(["a.txt"], GetArchivedFileNames(Assert.Single(GetArchives(MaskName + "A"))));
        Assert.Equal(["b.txt"], GetArchivedFileNames(Assert.Single(GetArchives(MaskName + "B"))));
        Assert.Equal(2, GetAllArchives().Length);
    }

    [Fact]
    public async Task Run_WhenSeparatelyAndKeyNotValidInFileName_SkipsThatFolderAndFails()
    {
        // Arrange
        _backupSeparately = true;
        AddSourceFolder("A", "a.txt");
        string invalidFolder = Path.GetDirectoryName(CreateSourceFile("Invalid", "invalid.txt"))!;
        _backupFolderPaths["x/y"] = invalidFolder;
        AddSourceFolder("B", "b.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.False(result);
        Assert.Single(GetArchives(MaskName + "A"));
        Assert.Single(GetArchives(MaskName + "B"));
        Assert.Equal(2, GetAllArchives().Length);
        VerifyLogged(LogLevel.Error,
            $"Backup folder {invalidFolder} skipped: mask {MaskName}x/y contains characters not allowed in file names",
            Times.Once());
    }

    [Fact]
    public async Task Run_WhenNotSeparatelyAndKeyNotValidInFileName_ArchivesAllFolders()
    {
        // Arrange
        AddSourceFolder("A", "a.txt");
        _backupFolderPaths["x/y"] = Path.GetDirectoryName(CreateSourceFile("Invalid", "invalid.txt"))!;

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal(["a.txt", "invalid.txt"], GetArchivedFileNames(Assert.Single(GetAllArchives())));
    }

    [Fact]
    public async Task Run_WithFolderPattern_ArchivesEveryMatchingFolderSeparately()
    {
        // Arrange
        _backupSeparately = true;
        CreateSourceFile("1WorkDotnet", "dotnet.txt");
        CreateSourceFile("1WorkPackages", "packages.txt");
        CreateSourceFile("Other", "other.txt");
        _backupFolderPaths["W"] = Path.Combine(_sourceFolder, "1Work*");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal(["dotnet.txt"],
            GetArchivedFileNames(Assert.Single(GetArchives(MaskName + "W1WorkDotnet"))));
        Assert.Equal(["packages.txt"],
            GetArchivedFileNames(Assert.Single(GetArchives(MaskName + "W1WorkPackages"))));
        Assert.Equal(2, GetAllArchives().Length);
    }

    [Fact]
    public async Task Run_WithFolderPattern_ArchivesMatchingFoldersIntoOneArchive()
    {
        // Arrange
        CreateSourceFile("1WorkDotnet", "dotnet.txt");
        CreateSourceFile("Other", "other.txt");
        _backupFolderPaths["W"] = Path.Combine(_sourceFolder, "1Work*");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal(["dotnet.txt"], GetArchivedFileNames(Assert.Single(GetArchives(MaskName))));
    }

    [Fact]
    public async Task Run_WithExcludeSet_SkipsExcludedFiles()
    {
        // Arrange
        _excludes.Add("*.tmp");
        AddSourceFolder("A", "a.txt");
        CreateSourceFile("A", "skip.tmp");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal(["a.txt"], GetArchivedFileNames(Assert.Single(GetArchives(MaskName))));
    }

    [Fact]
    public async Task Run_AfterArchiving_LeavesNoTempFile()
    {
        // Arrange
        AddSourceFolder("A", "a.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Empty(Directory.GetFiles(_localPath, "*" + ArchivingTempExtension));
    }

    // ---------- Current period and old files ----------

    [Fact]
    public async Task Run_WhenBackupForCurrentPeriodExists_SkipsOnlyThatFolder()
    {
        // Arrange
        _backupSeparately = true;
        AddSourceFolder("A", "a.txt");
        AddSourceFolder("B", "b.txt");
        Directory.CreateDirectory(_localPath);
        string existing = CreateFile(_localPath, ArchiveName(MaskName + "A", DateTime.Now));

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal([existing], GetArchives(MaskName + "A"));
        Assert.Single(GetArchives(MaskName + "B"));
    }

    [Fact]
    public async Task Run_WithKeepLatestSchema_RemovesOlderBackups()
    {
        // Arrange
        _localSmartSchema = KeepLatestSchema;
        AddSourceFolder("A", "a.txt");
        Directory.CreateDirectory(_localPath);
        string old = CreateFile(_localPath, ArchiveName(MaskName, DateTime.Now.AddDays(-5)));

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.False(File.Exists(old));
        Assert.Single(GetArchives(MaskName));
    }

    [Fact]
    public async Task Run_WithKeepAllSchema_KeepsOlderBackups()
    {
        // Arrange
        AddSourceFolder("A", "a.txt");
        Directory.CreateDirectory(_localPath);
        string old = CreateFile(_localPath, ArchiveName(MaskName, DateTime.Now.AddDays(-5)));

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.True(File.Exists(old));
        Assert.Equal(2, GetAllArchives().Length);
    }

    // ---------- Archiver failure and cancellation ----------

    [Fact]
    public async Task Run_WhenArchiverFails_DeletesTempFileAndFails()
    {
        // Arrange
        UseFailingArchiver();
        AddSourceFolder("A", "a.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.False(result);
        Assert.Empty(Directory.GetFiles(_localPath));
        VerifyLogged(LogLevel.Information, "Upload Started...", Times.Never());
    }

    [Fact]
    public async Task Run_WhenSeparatelyAndArchiverFails_Fails()
    {
        // Arrange
        UseFailingArchiver();
        _backupSeparately = true;
        AddSourceFolder("A", "a.txt");
        AddSourceFolder("B", "b.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.False(result);
        Assert.Empty(GetAllArchives());
    }

    [Fact]
    public async Task Run_WhenProcessesCancelled_DoesNotArchive()
    {
        // Arrange
        AddSourceFolder("A", "a.txt");
        FilesBackupStepCommand sut = CreateSut();
        _processManager.CancelProcesses();

        // Act
        bool result = await sut.Run(CancellationToken.None);

        // Assert
        Assert.False(result);
        Assert.Empty(GetAllArchives());
    }

    // ---------- Upload ----------

    [Fact]
    public async Task Run_WhenUploadStorageIsOtherLocalFolder_UploadsArchive()
    {
        // Arrange
        AddSourceFolder("A", "a.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        string archive = Assert.Single(GetArchives(MaskName));
        Assert.True(File.Exists(Path.Combine(_uploadFolder, Path.GetFileName(archive))));
        VerifyLogged(LogLevel.Information, "Upload Started...", Times.Once());
    }

    [Fact]
    public async Task Run_WhenUploadStorageIsLocalFolderItself_DoesNotUpload()
    {
        // Arrange
        _uploadFileStoragePath = _localPath + Path.DirectorySeparatorChar;
        AddSourceFolder("A", "a.txt");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Single(GetArchives(MaskName));
        VerifyLogged(LogLevel.Information, "Upload Started...", Times.Never());
    }

    [Fact]
    public async Task Run_WhenBackupForCurrentPeriodExistsButNotUploaded_UploadsItWithoutNewArchive()
    {
        // Arrange
        AddSourceFolder("A", "a.txt");
        Directory.CreateDirectory(_localPath);
        string existing = CreateFile(_localPath, ArchiveName(MaskName, DateTime.Now));

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal([existing], GetArchives(MaskName));
        Assert.True(File.Exists(Path.Combine(_uploadFolder, Path.GetFileName(existing))));
        VerifyLogged(LogLevel.Information, "Upload Started...", Times.Once());
    }

    [Fact]
    public async Task Run_WhenBackupForCurrentPeriodExistsAndUploaded_DoesNotUploadAgain()
    {
        // Arrange
        AddSourceFolder("A", "a.txt");
        Directory.CreateDirectory(_localPath);
        string existing = CreateFile(_localPath, ArchiveName(MaskName, DateTime.Now));
        string uploaded = Path.Combine(_uploadFolder, Path.GetFileName(existing));
        await File.WriteAllTextAsync(uploaded, "uploaded");

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal([existing], GetArchives(MaskName));
        Assert.Equal("uploaded", await File.ReadAllTextAsync(uploaded));
    }

    [Fact]
    public async Task Run_WhenBackupForCurrentPeriodExistsAndUploadStorageIsLocalFolderItself_DoesNotUpload()
    {
        // Arrange
        _uploadFileStoragePath = _localPath + Path.DirectorySeparatorChar;
        AddSourceFolder("A", "a.txt");
        Directory.CreateDirectory(_localPath);
        string existing = CreateFile(_localPath, ArchiveName(MaskName, DateTime.Now));

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal([existing], GetArchives(MaskName));
        VerifyLogged(LogLevel.Information, "Upload Started...", Times.Never());
    }

    [Fact]
    public async Task Run_WhenOutsideTimeWindow_DoesNotArchiveButUploadsNotUploadedFiles()
    {
        // Arrange
        _holeEndTime = TimeSpan.Zero;
        AddSourceFolder("A", "a.txt");
        Directory.CreateDirectory(_localPath);
        string old = CreateFile(_localPath, ArchiveName(MaskName, DateTime.Now.AddDays(-1)));

        // Act
        bool result = await CreateSut().Run(CancellationToken.None);

        // Assert
        Assert.True(result);
        Assert.Equal([old], GetArchives(MaskName));
        Assert.True(File.Exists(Path.Combine(_uploadFolder, Path.GetFileName(old))));
    }

    // ---------- Helpers ----------

    private FilesBackupStepCommand CreateSut()
    {
        FilesBackupStepParameters parameters =
            FilesBackupStepParameters.Create(_logger.Object, false, _localPath, "Archiver", "Exclude", "Upload",
                MaskName, DateMask, "Local", "UploadSchema", _backupFolderPaths,
                new Archivers(new Dictionary<string, ArchiverData> { ["Archiver"] = _archiverData }),
                new ExcludeSets(new Dictionary<string, ExcludeSet>
                {
                    ["Exclude"] = new() { FolderFileMasks = _excludes }
                }),
                new FileStorages(new Dictionary<string, FileStorageData>
                {
                    ["Upload"] = new() { FileStoragePath = _uploadFileStoragePath }
                }),
                new SmartSchemas(new Dictionary<string, SmartSchema>
                {
                    ["Local"] = _localSmartSchema, ["UploadSchema"] = KeepAllSchema
                }), ProcLineId, _backupSeparately, ArchivingTempExtension, ".up!") ??
            throw new InvalidOperationException("Files backup parameters were not created");

        var jobStep = new FilesBackupStep
        {
            ProcLineId = ProcLineId,
            PeriodType = EPeriodType.Day,
            StartAt = DateTime.Today.AddDays(-10),
            HoleStartTime = TimeSpan.Zero,
            HoleEndTime = _holeEndTime
        };

        return new FilesBackupStepCommand(_logger.Object, false, parameters, _processManager, jobStep);
    }

    private void UseFailingArchiver()
    {
        _archiverData = new ArchiverData
        {
            Type = EArchiveType.Rar,
            //dotnet ჰოსტი rar-ის არგუმენტებით შეცდომით სრულდება
            CompressProgramPatch = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
                                   throw new InvalidOperationException("DOTNET_HOST_PATH is not set"),
            FileExtension = ".rar"
        };
    }

    private void AddSourceFolder(string key, string fileName)
    {
        _backupFolderPaths[key] = Path.GetDirectoryName(CreateSourceFile(key, fileName))!;
    }

    private string CreateSourceFile(string folderName, string fileName)
    {
        string folder = Directory.CreateDirectory(Path.Combine(_sourceFolder, folderName)).FullName;
        return CreateFile(folder, fileName);
    }

    private static string CreateFile(string folder, string fileName)
    {
        string filePath = Path.Combine(folder, fileName);
        File.WriteAllText(filePath, fileName);
        return filePath;
    }

    private static string ArchiveName(string prefix, DateTime date)
    {
        return prefix + date.ToString(DateMask, CultureInfo.InvariantCulture) + ArchiveExtension;
    }

    //ზუსტად prefix + თარიღი + გაფართოება სახელის მქონე არქივები
    private string[] GetArchives(string prefix)
    {
        var namePattern = new Regex($"^{Regex.Escape(prefix)}\\d{{14}}{Regex.Escape(ArchiveExtension)}$",
            RegexOptions.None, TimeSpan.FromSeconds(1));
        return [.. GetAllArchives().Where(f => namePattern.IsMatch(Path.GetFileName(f)))];
    }

    private string[] GetAllArchives()
    {
        return Directory.Exists(_localPath)
            ? [.. Directory.GetFiles(_localPath, "*" + ArchiveExtension).Order(StringComparer.Ordinal)]
            : [];
    }

    private static string[] GetArchivedFileNames(string archive)
    {
        using ZipArchive zip = ZipFile.OpenRead(archive);
        return [.. zip.Entries.Where(e => e.Name.Length > 0).Select(e => e.Name).Order(StringComparer.Ordinal)];
    }

    private void VerifyLogged(LogLevel logLevel, string message, Times times)
    {
        //Log is only matched here by Moq, nothing is logged
#pragma warning disable CA1873
        _logger.Verify(
            l => l.Log(logLevel, It.IsAny<EventId>(), It.Is<It.IsAnyType>((state, _) => state!.ToString() == message),
                It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);
#pragma warning restore CA1873
    }
}
