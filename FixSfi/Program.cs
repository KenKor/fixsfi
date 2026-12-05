using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace FixSfi;

/// <summary>
/// CLI tool that repairs Smallworld VMDS Super File Index (.sfi) files by rebuilding
/// local .ds paths and validating referenced files.
/// </summary>
internal static class Program
{
    /// <summary>
    /// Entry point.
    /// </summary>
    /// <param name="args">
    /// Optional directory path. A folder dropped on the executable in Windows Explorer
    /// arrives here as that path.
    /// </param>
    /// <returns>
    /// Exit code 0 for success, 1 when errors were found, 2 for invalid arguments.
    /// </returns>
    public static int Main(string[] args)
    {
        // Windows Explorer opens a new console window for the tool and closes it as soon
        // as the tool exits, so check this before running and pause at the end.
        var ownsConsoleWindow = OwnsConsoleWindow();

        // Everything written to the console also goes to a log file, so the result can be
        // read after the window has closed.
        var logBuffer = new StringWriter(CultureInfo.InvariantCulture);
        var originalOut = Console.Out;
        var originalError = Console.Error;
        Console.SetOut(new TeeTextWriter(originalOut, logBuffer));
        Console.SetError(new TeeTextWriter(originalError, logBuffer));

        string? logPath = null;
        int exitCode;
        try
        {
            exitCode = Run(args, path => logPath = path);
        }
        catch (Exception exception)
        {
            // Never end without a log or without the pause, whatever went wrong.
            Console.WriteLine();
            Console.WriteLine($"[ERROR] Unexpected error, the run was stopped: {exception}");
            exitCode = 1;
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }

        if (logPath is not null)
        {
            WriteLogFile(logPath, logBuffer.ToString());
        }

        if (ownsConsoleWindow)
        {
            PauseBeforeClosing();
        }

        return exitCode;
    }

    /// <summary>
    /// Runs the tool.
    /// </summary>
    /// <param name="args">Raw arguments passed to the process.</param>
    /// <param name="setLogPath">
    /// Called with the log file path once a folder is about to be scanned. No log file is
    /// written for help output or invalid arguments, because nothing is changed then.
    /// </param>
    /// <returns>Exit code, see <see cref="Main"/>.</returns>
    private static int Run(string[] args, Action<string> setLogPath)
    {
        var parseResult = TryParseArguments(args);
        if (!parseResult.Success)
        {
            Console.Error.WriteLine(parseResult.ErrorMessage);
            PrintUsage();
            return 2;
        }

        if (parseResult.ShowHelp)
        {
            PrintUsage();
            return 0;
        }

        var requestedPath = Path.GetFullPath(parseResult.TargetPath ?? Directory.GetCurrentDirectory());
        if (!Directory.Exists(requestedPath))
        {
            Console.Error.WriteLine($"Target path does not exist: {requestedPath}");
            return 2;
        }

        var targetPath = ResolveCanonicalPath(requestedPath);
        var logPath = BuildLogPath(targetPath);
        setLogPath(logPath);

        Console.WriteLine($"Target path: {targetPath}");
        if (!string.Equals(targetPath, requestedPath, StringComparison.Ordinal))
        {
            Console.WriteLine($"Resolved from: {requestedPath}");
        }

        Console.WriteLine($"Log file: {logPath}");

        // Skip folders that cannot be read (for example System Volume Information on a
        // drive root) instead of stopping the whole run.
        var sfiFiles = Directory
            .EnumerateFiles(targetPath, "*.sfi", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = 0
            })
            .Where(path => !IsBackupSfi(path))
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Console.WriteLine($"Found {sfiFiles.Count} .sfi file(s).");

        if (sfiFiles.Count == 0)
        {
            return 0;
        }

        var updatedCount = 0;
        var unchangedCount = 0;
        var caseFixCount = 0;
        var warningCount = 0;
        var errorCount = 0;
        var removedReport = new List<string>();

        foreach (var sfiFile in sfiFiles)
        {
            ProcessResult result;
            try
            {
                result = ProcessSfiFile(sfiFile);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                result = new ProcessResult { ParseError = $"Not changed: could not read: {exception.Message}" };
            }

            if (!string.IsNullOrWhiteSpace(result.ParseError))
            {
                Console.WriteLine($"[ERROR] {sfiFile}");
                Console.WriteLine($"        {result.ParseError}");
                errorCount++;
                continue;
            }

            if (result.WouldChange)
            {
                Console.WriteLine($"[UPDATED] {sfiFile}");
                Console.WriteLine($"          .ds entries: {result.CurrentEntryCount} -> {result.DesiredEntryCount}");
                Console.WriteLine($"          backup file: {result.BackupPath}");
                updatedCount++;
            }
            else
            {
                Console.WriteLine($"[OK] {sfiFile}");
                unchangedCount++;
            }

            foreach (var caseFix in result.CaseFixes)
            {
                Console.WriteLine($"[CASE FIXED] {sfiFile}");
                Console.WriteLine($"          {caseFix}");
                caseFixCount++;
            }

            foreach (var removed in result.RemovedEntries)
            {
                Console.WriteLine($"[WARNING] {sfiFile}");
                Console.WriteLine($"          Removed from .sfi: {removed}");
                removedReport.Add($"{sfiFile}: {removed}");
                warningCount++;
            }

            foreach (var fileError in result.FileErrors)
            {
                Console.WriteLine($"[ERROR] {sfiFile}");
                Console.WriteLine($"        {fileError}");
                errorCount++;
            }
        }

        Console.WriteLine();
        Console.WriteLine(
            $"Summary: changed={updatedCount}, unchanged={unchangedCount}, case fixes={caseFixCount}, " +
            $"warnings={warningCount}, errors={errorCount}");

        // Repeat the removed entries at the very end, so they are not lost in a long log.
        if (removedReport.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"WARNING: {removedReport.Count} .ds entr{(removedReport.Count == 1 ? "y was" : "ies were")} " +
                              "removed from .sfi files. The original .sfi files are kept as backups.");
            foreach (var line in removedReport)
            {
                Console.WriteLine($"  {line}");
            }
        }

        return errorCount > 0 ? 1 : 0;
    }

    /// <summary>
    /// Builds a unique log file path in the target folder:
    /// fixsfi.&lt;yyyyMMddHHmmss&gt;.log
    /// </summary>
    /// <param name="targetPath">Folder that is scanned.</param>
    /// <returns>Log file path that does not currently exist.</returns>
    private static string BuildLogPath(string targetPath)
    {
        var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var candidate = Path.Combine(targetPath, $"fixsfi.{timestamp}.log");
        var suffix = 1;

        while (File.Exists(candidate))
        {
            candidate = Path.Combine(targetPath, $"fixsfi.{timestamp}_{suffix}.log");
            suffix++;
        }

        return candidate;
    }

    /// <summary>
    /// Writes the log file. When the target folder cannot be written, the log goes to the
    /// temp folder instead, and the console says where.
    /// </summary>
    /// <param name="logPath">Preferred log file path.</param>
    /// <param name="content">Everything that was written to the console.</param>
    private static void WriteLogFile(string logPath, string content)
    {
        try
        {
            File.WriteAllText(logPath, content);
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            var fallbackPath = Path.Combine(Path.GetTempPath(), Path.GetFileName(logPath));
            try
            {
                File.WriteAllText(fallbackPath, content);
                Console.WriteLine($"Could not write {logPath} ({exception.Message}); log written to {fallbackPath}");
            }
            catch (Exception fallbackException) when (fallbackException is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine($"Could not write the log file: {exception.Message}");
            }
        }
    }

    /// <summary>
    /// Keeps the console window open until a key is pressed, so the result can be read.
    /// Closes by itself after a while, so a run in a hidden console (for example a scheduled
    /// task) does not wait forever; the log file still has the result.
    /// </summary>
    private static void PauseBeforeClosing()
    {
        var timeout = TimeSpan.FromMinutes(10);
        Console.WriteLine();
        Console.Write($"Press any key to close this window (it closes by itself after {timeout.TotalMinutes:0} minutes)...");

        var deadline = DateTime.UtcNow + timeout;
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                if (Console.KeyAvailable)
                {
                    Console.ReadKey(intercept: true);
                    return;
                }

                Thread.Sleep(100);
            }
        }
        catch (InvalidOperationException)
        {
            // No keyboard to read from: just close.
        }
    }

    /// <summary>
    /// Returns true when this process is the only one attached to its console. That is the
    /// case when the tool was started from Windows Explorer (double-click or a folder dropped
    /// on the executable), and not when it was started from a command prompt or script.
    /// </summary>
    /// <returns>True when the console window closes as soon as the tool exits.</returns>
    private static bool OwnsConsoleWindow()
    {
        if (!OperatingSystem.IsWindows() || Console.IsInputRedirected)
        {
            return false;
        }

        try
        {
            var processIds = new uint[2];
            return GetConsoleProcessList(processIds, (uint)processIds.Length) == 1;
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    /// <summary>
    /// Windows API: lists the processes attached to the current console.
    /// </summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetConsoleProcessList(uint[] processList, uint processCount);

    /// <summary>
    /// Resolves a directory path to its real on-disk location by expanding every
    /// symbolic link in the path, so that the absolute .ds paths written into .sfi
    /// files do not depend on which alias the tool was invoked through
    /// (for example /home/ken/vmds -> /vmds).
    /// </summary>
    /// <param name="path">Existing absolute directory path.</param>
    /// <returns>Canonical directory path, or the input when it cannot be resolved.</returns>
    private static string ResolveCanonicalPath(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root))
            {
                return path;
            }

            var current = root;
            var segments = path[root.Length..]
                .Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

            foreach (var segment in segments)
            {
                current = Path.Combine(current, segment);

                // Returns null when the component is not a symbolic link.
                var linkTarget = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
                if (linkTarget is not null)
                {
                    current = Path.GetFullPath(linkTarget.FullName);
                }
            }

            return Directory.Exists(current) ? current : path;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return path;
        }
    }

    /// <summary>
    /// Processes one .sfi file.
    /// </summary>
    /// <param name="sfiPath">Absolute or relative path to the .sfi file.</param>
    /// <returns>Structured result including change detection and validation errors.</returns>
    private static ProcessResult ProcessSfiFile(string sfiPath)
    {
        var (text, encoding) = ReadSfiText(sfiPath);
        var newLine = DetectLineEnding(text);

        var rawLines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (rawLines.Length > 0 && rawLines[^1].Length == 0)
        {
            rawLines = rawLines[..^1];
        }

        if (rawLines.Length < 2)
        {
            return new ProcessResult
            {
                ParseError = "Invalid .sfi file: expected at least 2 lines."
            };
        }

        var identifierLine = rawLines[0];
        var databaseLine = rawLines[1];
        var currentDsEntries = rawLines
            .Skip(2)
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();

        var directory = Path.GetDirectoryName(sfiPath) ?? ".";
        var baseName = Path.GetFileNameWithoutExtension(sfiPath);

        var folderFiles = Directory
            .EnumerateFiles(directory, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 })
            .Select(Path.GetFullPath)
            .ToList();

        // Only <base>.ds and numbered <base>-N.ds / <base>_N.ds belong to this .sfi; a file
        // such as gis_ace.ds belongs to gis_ace.sfi, not to gis.sfi. The base name is matched
        // without regard to case, so Windows and Linux find the same files.
        var desiredDsEntries = folderFiles
            .Where(path => IsOwnDsFile(Path.GetFileName(path), baseName))
            .ToList();
        desiredDsEntries.Sort((left, right) => CompareDsPaths(left, right, baseName));

        if (desiredDsEntries.Count == 0)
        {
            return new ProcessResult
            {
                ParseError = $"Not changed: no {baseName}.ds, {baseName}-N.ds or {baseName}_N.ds file in this " +
                             "folder, so the .sfi would have no entries."
            };
        }

        var wouldChange = !currentDsEntries.SequenceEqual(desiredDsEntries, StringComparer.Ordinal);

        var result = new ProcessResult
        {
            WouldChange = wouldChange,
            CurrentEntryCount = currentDsEntries.Count,
            DesiredEntryCount = desiredDsEntries.Count,
            BackupPath = BuildBackupPath(sfiPath)
        };

        // The paths in the .sfi usually come from another machine (often Linux), so only the
        // file name of each entry is compared, case-sensitively, with the files in the folder
        // of the .sfi. Every entry that will not be in the rewritten .sfi is reported.
        var desiredFileNames = desiredDsEntries.Select(Path.GetFileName).OfType<string>().ToList();
        var folderFileNames = folderFiles.Select(Path.GetFileName).OfType<string>().ToList();
        var claimedFileNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in currentDsEntries)
        {
            var listedName = GetFileNameFromAnyPath(entry);

            var matchedName = desiredFileNames.FirstOrDefault(
                                  name => string.Equals(name, listedName, StringComparison.Ordinal))
                              ?? desiredFileNames.FirstOrDefault(
                                  name => string.Equals(name, listedName, StringComparison.OrdinalIgnoreCase));

            if (matchedName is null)
            {
                var inFolder = folderFileNames.Any(
                    name => string.Equals(name, listedName, StringComparison.OrdinalIgnoreCase));
                var reason = inFolder
                    ? $"the file is here, but it is not {baseName}.ds, {baseName}-N.ds or {baseName}_N.ds"
                    : "the file is not in this folder";
                result.RemovedEntries.Add($"{entry.Trim()} ({reason})");
                continue;
            }

            if (!claimedFileNames.Add(matchedName))
            {
                result.RemovedEntries.Add($"{entry.Trim()} (duplicate: {matchedName} is already listed)");
                continue;
            }

            if (!string.Equals(matchedName, listedName, StringComparison.Ordinal))
            {
                result.CaseFixes.Add($"{listedName} -> {matchedName}");
            }
        }

        if (wouldChange)
        {
            var updatedLines = new List<string>(2 + desiredDsEntries.Count)
            {
                identifierLine,
                databaseLine
            };
            updatedLines.AddRange(desiredDsEntries);
            var updatedText = string.Join(newLine, updatedLines) + newLine;

            // Encode before touching anything, so a path that the file's encoding cannot hold
            // leaves the .sfi as it is.
            byte[] updatedBytes;
            try
            {
                updatedBytes = [.. encoding.GetPreamble(), .. encoding.GetBytes(updatedText)];
            }
            catch (EncoderFallbackException exception)
            {
                return new ProcessResult
                {
                    ParseError = $"Not changed: a .ds path cannot be written in this file's encoding " +
                                 $"({encoding.WebName}): {exception.Message}"
                };
            }

            // Never change an .sfi without a backup: write only once the original has been
            // renamed, and put the original back if writing fails.
            try
            {
                File.Move(sfiPath, result.BackupPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return new ProcessResult
                {
                    ParseError = $"Not changed: could not create backup {result.BackupPath}: {exception.Message}"
                };
            }

            try
            {
                File.WriteAllBytes(sfiPath, updatedBytes);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                try
                {
                    if (File.Exists(sfiPath))
                    {
                        File.Delete(sfiPath);
                    }

                    File.Move(result.BackupPath, sfiPath);
                }
                catch (Exception restoreException) when (restoreException is IOException or UnauthorizedAccessException)
                {
                    return new ProcessResult
                    {
                        ParseError = $"Could not write the updated file ({exception.Message}) and could not put " +
                                     $"the original back ({restoreException.Message}). The original is kept as " +
                                     $"{result.BackupPath}; rename it to {Path.GetFileName(sfiPath)} to restore it."
                    };
                }

                return new ProcessResult
                {
                    ParseError = $"Not changed: could not write the updated file: {exception.Message}"
                };
            }
        }

        foreach (var entry in desiredDsEntries)
        {
            if (new FileInfo(entry).Length <= 0)
            {
                result.FileErrors.Add($"Empty .ds file (0 bytes): {entry}");
            }
        }

        return result;
    }

    /// <summary>
    /// Returns true for the .ds files that belong to an .sfi: &lt;base&gt;.ds and the
    /// numbered &lt;base&gt;-N.ds and &lt;base&gt;_N.ds, without regard to case.
    /// </summary>
    /// <param name="fileName">File name to test.</param>
    /// <param name="baseName">Name of the .sfi without extension.</param>
    /// <returns>True when the file belongs to the .sfi.</returns>
    private static bool IsOwnDsFile(string? fileName, string baseName)
    {
        if (fileName is null || !fileName.EndsWith(".ds", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stem = fileName[..^3];
        return string.Equals(stem, baseName, StringComparison.OrdinalIgnoreCase) ||
               TryParseDsSuffixNumber(stem, baseName).HasValue;
    }

    /// <summary>
    /// Reads an .sfi so that writing it back gives the same bytes for the lines that are
    /// kept: valid UTF-8 (with or without byte order mark) is read as UTF-8, anything else
    /// as Latin-1, which maps every byte to one character and back.
    /// </summary>
    /// <param name="sfiPath">Path to the .sfi file.</param>
    /// <returns>The text and the encoding to write it back with.</returns>
    private static (string Text, Encoding Encoding) ReadSfiText(string sfiPath)
    {
        var bytes = File.ReadAllBytes(sfiPath);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

        try
        {
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: hasBom, throwOnInvalidBytes: true);
            return (utf8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0)), utf8);
        }
        catch (DecoderFallbackException)
        {
            var latin1 = Encoding.GetEncoding(
                "iso-8859-1", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            return (latin1.GetString(bytes), latin1);
        }
    }

    /// <summary>
    /// Returns the file name part of a path written on any platform, so both
    /// <c>/vmds/gis.ds</c> and <c>C:\vmds\gis.ds</c> give <c>gis.ds</c>.
    /// </summary>
    /// <param name="path">Path as written in the .sfi file.</param>
    /// <returns>File name, or an empty string when there is none.</returns>
    private static string GetFileNameFromAnyPath(string path)
    {
        var trimmed = path.Trim();
        var lastSeparator = trimmed.LastIndexOfAny(['/', '\\']);
        return trimmed[(lastSeparator + 1)..];
    }

    /// <summary>
    /// Builds a unique timestamped backup path in the format:
    /// &lt;name&gt;.&lt;yyyyMMddHHmmss&gt;.sfi
    /// </summary>
    /// <param name="sfiPath">Original .sfi path.</param>
    /// <returns>Backup file path that does not currently exist.</returns>
    private static string BuildBackupPath(string sfiPath)
    {
        var directory = Path.GetDirectoryName(sfiPath) ?? ".";
        var baseName = Path.GetFileNameWithoutExtension(sfiPath);
        var timestamp = DateTime.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var candidate = Path.Combine(directory, $"{baseName}.{timestamp}.sfi");
        var suffix = 1;

        while (File.Exists(candidate))
        {
            candidate = Path.Combine(directory, $"{baseName}.{timestamp}_{suffix}.sfi");
            suffix++;
        }

        return candidate;
    }

    /// <summary>
    /// Preserves the original line ending style when rewriting a file.
    /// </summary>
    /// <param name="content">Full file text.</param>
    /// <returns><c>\r\n</c> when CRLF is detected; otherwise <c>\n</c>.</returns>
    private static string DetectLineEnding(string content)
    {
        return content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
    }

    /// <summary>
    /// Sorts matched .ds paths in domain order:
    /// 1) &lt;base&gt;.ds
    /// 2) numbered suffix variants (for example -1, -2, _1, _2)
    /// 3) lexical fallback for any other matches.
    /// </summary>
    /// <param name="leftPath">Left path to compare.</param>
    /// <param name="rightPath">Right path to compare.</param>
    /// <param name="baseName">Base name from the .sfi file.</param>
    /// <returns>Comparison result compatible with <see cref="List{T}.Sort(Comparison{T})"/>.</returns>
    private static int CompareDsPaths(string leftPath, string rightPath, string baseName)
    {
        var leftName = Path.GetFileNameWithoutExtension(leftPath);
        var rightName = Path.GetFileNameWithoutExtension(rightPath);

        var leftIsBase = string.Equals(leftName, baseName, StringComparison.OrdinalIgnoreCase);
        var rightIsBase = string.Equals(rightName, baseName, StringComparison.OrdinalIgnoreCase);
        if (leftIsBase && !rightIsBase)
        {
            return -1;
        }

        if (!leftIsBase && rightIsBase)
        {
            return 1;
        }

        var leftNumber = TryParseDsSuffixNumber(leftName, baseName);
        var rightNumber = TryParseDsSuffixNumber(rightName, baseName);

        if (leftNumber.HasValue && rightNumber.HasValue)
        {
            var numberComparison = leftNumber.Value.CompareTo(rightNumber.Value);
            if (numberComparison != 0)
            {
                return numberComparison;
            }
        }
        else if (leftNumber.HasValue && !rightNumber.HasValue)
        {
            return -1;
        }
        else if (!leftNumber.HasValue && rightNumber.HasValue)
        {
            return 1;
        }

        var ignoreCase = string.Compare(leftPath, rightPath, StringComparison.OrdinalIgnoreCase);
        return ignoreCase != 0 ? ignoreCase : string.CompareOrdinal(leftPath, rightPath);
    }

    /// <summary>
    /// Parses numeric .ds suffix from file names like "&lt;base&gt;-7" or "&lt;base&gt;_7".
    /// </summary>
    /// <param name="fileNameWithoutExtension">Name without extension.</param>
    /// <param name="baseName">Expected base prefix.</param>
    /// <returns>Parsed integer suffix when present; otherwise null.</returns>
    private static int? TryParseDsSuffixNumber(string fileNameWithoutExtension, string baseName)
    {
        if (!fileNameWithoutExtension.StartsWith(baseName, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var suffix = fileNameWithoutExtension[baseName.Length..];
        if (suffix.Length < 2)
        {
            return null;
        }

        var first = suffix[0];
        if (first != '-' && first != '_')
        {
            return null;
        }

        return int.TryParse(suffix[1..], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    /// <summary>
    /// Parses command line arguments.
    /// </summary>
    /// <param name="args">Raw arguments passed to the process.</param>
    /// <returns>Argument parse result with validation status.</returns>
    private static ParseResult TryParseArguments(string[] args)
    {
        var result = new ParseResult { Success = true };

        foreach (var rawArg in args)
        {
            // Windows passes a dropped drive root as "D:\" in quotes, which arrives as D:"
            var arg = rawArg.Trim('"');

            // A bare "D:" means the current folder on drive D, not its root; when it came
            // from a dropped drive root, put the backslash back.
            if (OperatingSystem.IsWindows() && rawArg.EndsWith('"') && arg.Length == 2 &&
                char.IsAsciiLetter(arg[0]) && arg[1] == ':')
            {
                arg += "\\";
            }

            if (string.Equals(arg, "--help", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "-h", StringComparison.OrdinalIgnoreCase))
            {
                result.ShowHelp = true;
                return result;
            }

            // Old mode flag: the tool now always writes, so --apply changes nothing.
            if (string.Equals(arg, "--apply", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // Old dry-run flag: stop, so a user who asks for a dry run gets no changes.
            if (string.Equals(arg, "--what-if", StringComparison.OrdinalIgnoreCase))
            {
                result.Success = false;
                result.ErrorMessage =
                    "Warning: --what-if is no longer supported. FixSfi now always writes its changes " +
                    "(and keeps a backup of each changed .sfi). Nothing was changed.";
                return result;
            }

            if (arg.StartsWith("-", StringComparison.Ordinal))
            {
                result.Success = false;
                result.ErrorMessage = $"Unknown option: {arg}";
                return result;
            }

            if (!string.IsNullOrWhiteSpace(result.TargetPath))
            {
                result.Success = false;
                result.ErrorMessage = "Only one path argument is allowed.";
                return result;
            }

            result.TargetPath = arg;
        }

        return result;
    }

    /// <summary>
    /// Determines whether a .sfi file name matches the tool's backup pattern:
    /// "&lt;name&gt;.&lt;digits&gt;.sfi" or "&lt;name&gt;.&lt;digits&gt;_&lt;digits&gt;.sfi".
    /// </summary>
    /// <param name="path">Path to test.</param>
    /// <returns>True when the file should be treated as a backup and skipped.</returns>
    private static bool IsBackupSfi(string path)
    {
        if (!string.Equals(Path.GetExtension(path), ".sfi", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var nameWithoutExtension = Path.GetFileNameWithoutExtension(path);
        var lastDotIndex = nameWithoutExtension.LastIndexOf('.');
        if (lastDotIndex <= 0 || lastDotIndex >= nameWithoutExtension.Length - 1)
        {
            return false;
        }

        var suffix = nameWithoutExtension[(lastDotIndex + 1)..];
        if (AllDigits(suffix))
        {
            return true;
        }

        // Also treat "<name>.<digits>_<counter>.sfi" as backup when timestamp collides.
        var underscoreIndex = suffix.IndexOf('_');
        if (underscoreIndex <= 0 || underscoreIndex >= suffix.Length - 1)
        {
            return false;
        }

        var left = suffix[..underscoreIndex];
        var right = suffix[(underscoreIndex + 1)..];
        return AllDigits(left) && AllDigits(right);
    }

    /// <summary>
    /// Returns true when all characters in a string are ASCII digits.
    /// </summary>
    /// <param name="value">Input text.</param>
    /// <returns>True only for non-empty digit-only strings.</returns>
    private static bool AllDigits(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Prints CLI usage help text.
    /// </summary>
    private static void PrintUsage()
    {
        Console.WriteLine("Usage:");
        Console.WriteLine("  fixsfi [path]");
        Console.WriteLine();
        Console.WriteLine("  path      Folder to scan for .sfi files, including all subfolders.");
        Console.WriteLine("            Default: current directory.");
        Console.WriteLine();
        Console.WriteLine("Changes are written straight away. Each changed .sfi is first renamed to");
        Console.WriteLine("<name>.<yyyyMMddHHmmss>.sfi as a backup. Entries that are removed from an");
        Console.WriteLine(".sfi are listed at the end. A log file fixsfi.<yyyyMMddHHmmss>.log is");
        Console.WriteLine("written in the scanned folder.");
        Console.WriteLine();
        Console.WriteLine("Exit codes: 0 = done, 1 = done with errors, 2 = invalid arguments or path.");
        Console.WriteLine();
        Console.WriteLine("On Windows you can also drop a folder or drive on fixsfi.exe in Explorer.");
    }

    /// <summary>
    /// Parsed command line arguments.
    /// </summary>
    private sealed class ParseResult
    {
        /// <summary>
        /// True when parsing succeeded.
        /// </summary>
        public bool Success { get; set; }

        /// <summary>
        /// Error message for invalid arguments.
        /// </summary>
        public string? ErrorMessage { get; set; }

        /// <summary>
        /// True when help output was requested.
        /// </summary>
        public bool ShowHelp { get; set; }

        /// <summary>
        /// Optional target directory to scan.
        /// </summary>
        public string? TargetPath { get; set; }
    }

    /// <summary>
    /// Per-file processing outcome.
    /// </summary>
    private sealed class ProcessResult
    {
        /// <summary>
        /// True when local .ds list differs from current .sfi content.
        /// </summary>
        public bool WouldChange { get; set; }

        /// <summary>
        /// Number of .ds entries currently stored in the file.
        /// </summary>
        public int CurrentEntryCount { get; set; }

        /// <summary>
        /// Number of .ds entries discovered locally from &lt;base&gt;*.ds.
        /// </summary>
        public int DesiredEntryCount { get; set; }

        /// <summary>
        /// Backup path reserved for this operation.
        /// </summary>
        public string BackupPath { get; set; } = string.Empty;

        /// <summary>
        /// Parse error when the .sfi does not have the required structure.
        /// </summary>
        public string? ParseError { get; set; }

        /// <summary>
        /// Entries of the .sfi that are not in the rewritten .sfi, each with the reason.
        /// </summary>
        public List<string> RemovedEntries { get; } = new();

        /// <summary>
        /// Entries whose file name was cased differently from the file on disk, as
        /// "listed -> on disk". The rewritten .sfi uses the name on disk.
        /// </summary>
        public List<string> CaseFixes { get; } = new();

        /// <summary>
        /// Validation errors for missing/empty .ds files.
        /// </summary>
        public List<string> FileErrors { get; } = new();
    }

    /// <summary>
    /// Text writer that writes everything to two writers: the console and the log buffer.
    /// </summary>
    private sealed class TeeTextWriter(TextWriter first, TextWriter second) : TextWriter
    {
        /// <inheritdoc />
        public override Encoding Encoding => first.Encoding;

        /// <inheritdoc />
        public override void Write(char value)
        {
            first.Write(value);
            second.Write(value);
        }

        /// <inheritdoc />
        public override void Write(string? value)
        {
            first.Write(value);
            second.Write(value);
        }

        /// <inheritdoc />
        public override void WriteLine(string? value)
        {
            first.WriteLine(value);
            second.WriteLine(value);
        }

        /// <inheritdoc />
        public override void Flush()
        {
            first.Flush();
            second.Flush();
        }
    }
}
