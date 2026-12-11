using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.Logging;
using SystemTools.SystemToolsShared;

namespace ReplicatorShared.Data;

//დასაბექაპებელი ფოლდერების სიაში შაბლონიანი გზების გაშლა.
//შაბლონი (* და ?) დასაშვებია მხოლოდ გზის ბოლო ნაწილში, მაგალითად D:\1Work*
//შაბლონში ჩამჯდარი ყოველი ფოლდერი სიაში ემატება ნიღბის კოდით: ჩანაწერის გასაღები + ფოლდერის სახელი
public static class BackupFolderPathsExpander
{
    private static readonly char[] WildcardChars = ['*', '?'];

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static Dictionary<string, string> Expand(Dictionary<string, string> backupFolderPaths, bool useConsole,
        ILogger? logger = null)
    {
        var result = new Dictionary<string, string>();
        var addedPaths = new HashSet<string>(PathComparer);

        //ჯერ ჩვეულებრივი გზები, რომ შაბლონით ნაპოვნმა ფოლდერმა მათი გასაღები არ დაიკავოს
        foreach (KeyValuePair<string, string> kvp in backupFolderPaths.Where(x => !IsPattern(x.Value)))
        {
            if (addedPaths.Add(NormalizePath(kvp.Value)))
            {
                result.Add(kvp.Key, kvp.Value);
            }
        }

        foreach (KeyValuePair<string, string> kvp in backupFolderPaths.Where(x => IsPattern(x.Value)))
        {
            foreach (string folderPath in GetMatchingFolders(kvp.Value, useConsole, logger))
            {
                if (!addedPaths.Add(NormalizePath(folderPath)))
                {
                    continue;
                }

                string mask = kvp.Key + Path.GetFileName(folderPath);
                if (!result.TryAdd(mask, folderPath))
                {
                    StShared.WriteWarningLine(
                        $"Folder {folderPath} skipped: mask {mask} is already used by {result[mask]}", useConsole,
                        logger);
                }
            }
        }

        return result;
    }

    private static string[] GetMatchingFolders(string pathPattern, bool useConsole, ILogger? logger)
    {
        string? parentPath = Path.GetDirectoryName(pathPattern);
        string namePattern = Path.GetFileName(pathPattern);

        if (string.IsNullOrEmpty(parentPath) || string.IsNullOrEmpty(namePattern) || IsPattern(parentPath))
        {
            StShared.WriteWarningLine(
                $"Backup folder pattern {pathPattern} is not valid: wildcards are allowed only in the last part of the path",
                useConsole, logger);
            return [];
        }

        if (!Directory.Exists(parentPath))
        {
            StShared.WriteWarningLine($"Folder {parentPath} of backup folder pattern {pathPattern} does not exist",
                useConsole, logger);
            return [];
        }

        string[] folders = [.. Directory.GetDirectories(parentPath, namePattern).Order(PathComparer)];
        if (folders.Length == 0)
        {
            StShared.WriteWarningLine($"No folders match backup folder pattern {pathPattern}", useConsole, logger);
        }

        return folders;
    }

    private static bool IsPattern(string path)
    {
        return path.IndexOfAny(WildcardChars) >= 0;
    }

    private static string NormalizePath(string path)
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }
}
