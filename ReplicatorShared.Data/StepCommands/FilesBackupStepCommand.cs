using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using ParametersManagement.LibFileParameters.Models;
using Polly;
using ReplicatorShared.Data.StepParameters;
using ReplicatorShared.Data.Steps;
using ReplicatorShared.Data.ToolActions;
using SystemTools.BackgroundTasks;
using SystemTools.SystemToolsShared;
using ToolsManagement.CompressionManagement;
using WebAgentContracts.WebAgentDatabasesApiContracts.V1.Responses;

namespace ReplicatorShared.Data.StepCommands;

public sealed class FilesBackupStepCommand : ProcessesToolAction
{
    private readonly JobStep _jobStep;
    private readonly ILogger _logger;
    private readonly FilesBackupStepParameters _par;
    private readonly bool _useConsole;

    // ReSharper disable once ConvertToPrimaryConstructor
    public FilesBackupStepCommand(ILogger logger, bool useConsole, FilesBackupStepParameters par,
        ProcessManager processManager, JobStep jobStep, ResiliencePipeline<bool>? retryPipeline = null) : base(logger,
        null, null, processManager, "Files Backup", jobStep.ProcLineId, retryPipeline)
    {
        _logger = logger;
        _useConsole = useConsole;
        _par = par;
        _jobStep = jobStep;
    }

    protected override async ValueTask<bool> RunAction(CancellationToken cancellationToken = default)
    {
        _logger.LogInformation("Checking parameters...");

        string localPath = _par.LocalPath;

        //1. თუ ლოკალური ფოლდერი არ არსებობს, შეიქმნას
        if (!Directory.Exists(localPath))
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                _logger.LogInformation("Creating local folder {LocalPath}", localPath);
            }

            Directory.CreateDirectory(localPath);
        }

        //შაბლონიანი გზები (მაგ. D:\1Work*) გაიშალოს შესაბამის არსებულ ფოლდერებად
        Dictionary<string, string> backupFolderPaths =
            BackupFolderPathsExpander.Expand(_par.BackupFolderPaths, _useConsole, _logger);

        if (!_par.BackupSeparately)
        {
            return await ExecuteBackup(_par.MaskName, [.. backupFolderPaths.Select(s => s.Value)], _par.Archiver,
                _par.ExcludeSet, _par.UploadFileStorage, cancellationToken);
        }

        var allMasksValid = true;
        foreach (KeyValuePair<string, string> kvpBackupFolderPath in backupFolderPaths)
        {
            string maskName = _par.MaskName + kvpBackupFolderPath.Key;

            //ნიღაბი არქივის ფაილის სახელში ჯდება, ამიტომ მასში დაუშვებელი სიმბოლოები არ უნდა იყოს
            if (maskName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                StShared.WriteErrorLine(
                    $"Backup folder {kvpBackupFolderPath.Value} skipped: mask {maskName} contains characters not allowed in file names",
                    _useConsole, _logger);
                allMasksValid = false;
                continue;
            }

            if (!await ExecuteBackup(maskName, [kvpBackupFolderPath.Value], _par.Archiver, _par.ExcludeSet,
                    _par.UploadFileStorage, cancellationToken))
            {
                return false;
            }
        }

        return allMasksValid;
    }

    private async ValueTask<bool> ExecuteBackup(string maskName, string[] sources, Archiver archiver,
        ExcludeSet excludeSet, FileStorageData uploadFileStorage, CancellationToken cancellationToken = default)
    {
        if (ProcessManager is not null && ProcessManager.CheckCancellation())
        {
            return false;
        }

        string backupFileNamePrefix = maskName;
        string backupFileNameSuffix = archiver.FileExtension.AddNeedLeadPart(".");

        //შემოწმდეს ამ პერიოდში უკვე ხომ არ არის გაკეთებული ამ ბაზის ბექაპი
        //თუ გაკეთებულია, ახალი არქივი არ იქმნება, მაგრამ შემოწმდეს და აიტვირთოს ჯერ აუტვირთავი ფაილები
        //(მაგალითად, თუ წინა პროცესი არქივის შექმნის შემდეგ, ატვირთვამდე შეჩერდა)
        if (HaveCurrentPeriodFile(backupFileNamePrefix, _par.DateMask, backupFileNameSuffix))
        {
            await RunUpload(string.Empty, backupFileNamePrefix, backupFileNameSuffix, uploadFileStorage,
                cancellationToken);
            return true;
        }

        string backupFileName =
            $"{backupFileNamePrefix}{DateTime.Now.ToString(_par.DateMask, CultureInfo.InvariantCulture)}{backupFileNameSuffix}";
        string backupFileFullName = Path.Combine(_par.LocalPath, backupFileName);

        string tempFileName = backupFileFullName + _par.ArchivingTempExtension.AddNeedLeadPart(".");

        if (!archiver.SourcesToArchive(sources, tempFileName, [.. excludeSet.FolderFileMasks]))
        {
            File.Delete(tempFileName);
            return false;
        }

        File.Move(tempFileName, backupFileFullName);

        //წაიშალოს ადრე შექმნილი დაძველებული ფაილები
        _par.LocalWorkFileManager.RemoveRedundantFiles(backupFileNamePrefix, _par.DateMask, backupFileNameSuffix,
            _par.LocalSmartSchema);

        await RunUpload(backupFileName, backupFileNamePrefix, backupFileNameSuffix, uploadFileStorage,
            cancellationToken);

        return true;
    }

    //UploadToolAction ტვირთავს ნიღბის (პრეფიქსი, თარიღის ფორმატი, სუფიქსი) შესაბამის ყველა ლოკალურ ფაილს,
    //რომელიც ფაილსაცავში ჯერ არ არის; ფაილის სახელს არ იყენებს
    private async ValueTask RunUpload(string backupFileName, string backupFileNamePrefix,
        string backupFileNameSuffix, FileStorageData uploadFileStorage, CancellationToken cancellationToken)
    {
        var backupFileParameters = new BackupFileParameters(null, backupFileName, backupFileNamePrefix,
            backupFileNameSuffix, _par.DateMask);

        var uploadToolAction =
            new UploadToolAction(_logger, ProcessManager, _par.UploadParameters, backupFileParameters);

        ProcessesToolAction? nextAction =
            NeedUpload(uploadFileStorage) ? uploadToolAction : uploadToolAction.GetNextAction();
        await RunNextAction(nextAction, cancellationToken);
    }

    private bool HaveCurrentPeriodFile(string processName, string dateMask, string extension)
    {
        var currentPeriodFileChecker = new CurrentPeriodFileChecker(_jobStep.PeriodType, _jobStep.StartAt,
            _jobStep.HoleStartTime, _jobStep.HoleEndTime, processName, dateMask, extension, _par.LocalWorkFileManager);
        return currentPeriodFileChecker.HaveCurrentPeriodFile();
    }

    private bool NeedUpload(FileStorageData uploadFileStorage)
    {
        if (uploadFileStorage.FileStoragePath is null)
        {
            StShared.WriteWarningLine("uploadFileStorage.FileStoragePath does not specified", _useConsole, _logger);
            return false;
        }

        //თუ ასატვირთი ფაილსაცავი ქსელურია, აქაჩვა გვჭირდება
        if (!FileStat.IsFileSchema(uploadFileStorage.FileStoragePath))
        {
            return true;
        }

        //თუ ატვირთვის ფაილსაცავი ლოკალურია და მისი ფოლდერი ემთხვევა ლოკალურ ფოლდერს
        //მაშინ აქაჩვა არ გვჭირდება
        //თუ ფოლდერები არ ემთხვევა აქაჩვა გვჭირდება
        return FileStat.NormalizePath(_par.LocalPath) != FileStat.NormalizePath(uploadFileStorage.FileStoragePath);
    }
}
