using System.Globalization;
using System.Runtime.InteropServices;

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
    /// Exit code 0 for success, 1 when validation errors are found, 2 for invalid arguments.
    /// </returns>
    public static int Main(string[] args)
    {
        // Windows Explorer opens a new console window for the tool and closes it as soon
        // as the tool exits, so check this before running and pause at the end.
        var ownsConsoleWindow = OwnsConsoleWindow();

        var removedReport = new List<string>();
        var exitCode = Run(args, removedReport);

        if (ownsConsoleWindow)
        {
            // Started from Explorer: the log is easy to miss, so also show removed entries
            // in a message box.
            if (removedReport.Count > 0)
            {
                ShowRemovedEntriesPopup(removedReport);
            }

            Console.WriteLine();
            Console.Write("Press any key to close this window...");
            Console.ReadKey(intercept: true);
        }

        return exitCode;
    }

    /// <summary>
    /// Runs the tool.
    /// </summary>
    /// <param name="args">Raw arguments passed to the process.</param>
    /// <param name="removedReport">
    /// Receives one line per .sfi entry that was removed, as "&lt;sfi&gt;: &lt;entry&gt; (&lt;reason&gt;)".
    /// </param>
    /// <returns>Exit code, see <see cref="Main"/>.</returns>
    private static int Run(string[] args, List<string> removedReport)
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

        Console.WriteLine($"Target path: {targetPath}");
        if (!string.Equals(targetPath, requestedPath, StringComparison.Ordinal))
        {
            Console.WriteLine($"Resolved from: {requestedPath}");
        }

        var sfiFiles = Directory
            .EnumerateFiles(targetPath, "*.sfi", SearchOption.AllDirectories)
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

        foreach (var sfiFile in sfiFiles)
        {
            var result = ProcessSfiFile(sfiFile);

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
    /// Shows the removed .sfi entries in a Windows message box.
    /// </summary>
    /// <param name="removedReport">Lines as collected by <see cref="Run"/>.</param>
    private static void ShowRemovedEntriesPopup(List<string> removedReport)
    {
        const int maxLines = 15;
        var text = $"{removedReport.Count} .ds entries were removed from .sfi files.\n" +
                   "The original .sfi files are kept as backups.\n\n" +
                   string.Join("\n", removedReport.Take(maxLines));
        if (removedReport.Count > maxLines)
        {
            text += $"\n... and {removedReport.Count - maxLines} more, see the console window.";
        }

        try
        {
            MessageBoxW(IntPtr.Zero, text, "FixSfi - entries removed", MbOk | MbIconWarning);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            // No message box available; the list is already at the end of the log.
        }
    }

    private const uint MbOk = 0x00000000;
    private const uint MbIconWarning = 0x00000030;

    /// <summary>
    /// Windows API: shows a message box.
    /// </summary>
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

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
        var text = File.ReadAllText(sfiPath);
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
        // Match the base name without regard to case, so Windows and Linux find the same
        // files and no .ds file is left out only because its name is cased differently.
        var desiredDsEntries = Directory
            .EnumerateFiles(
                directory,
                $"{baseName}*.ds",
                new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive })
            .Select(Path.GetFullPath)
            .ToList();
        desiredDsEntries.Sort((left, right) => CompareDsPaths(left, right, baseName));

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
        var folderFileNames = Directory
            .EnumerateFiles(directory)
            .Select(Path.GetFileName)
            .OfType<string>()
            .ToList();

        foreach (var entry in currentDsEntries)
        {
            var listedName = GetFileNameFromAnyPath(entry);
            if (desiredFileNames.Contains(listedName, StringComparer.Ordinal))
            {
                continue;
            }

            var differentCase = desiredFileNames.FirstOrDefault(
                name => string.Equals(name, listedName, StringComparison.OrdinalIgnoreCase));
            if (differentCase is not null)
            {
                result.CaseFixes.Add($"{listedName} -> {differentCase}");
                continue;
            }

            var inFolder = folderFileNames.Any(
                name => string.Equals(name, listedName, StringComparison.OrdinalIgnoreCase));
            var reason = inFolder
                ? $"the file is here, but its name does not match {baseName}*.ds"
                : "the file is not in this folder";
            result.RemovedEntries.Add($"{entry.Trim()} ({reason})");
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
                File.WriteAllText(sfiPath, updatedText);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                File.Delete(sfiPath);
                File.Move(result.BackupPath, sfiPath);
                return new ProcessResult
                {
                    ParseError = $"Not changed: could not write the updated file: {exception.Message}"
                };
            }
        }

        foreach (var entry in desiredDsEntries)
        {
            if (!File.Exists(entry))
            {
                result.FileErrors.Add($"Missing .ds file: {entry}");
                continue;
            }

            var fileInfo = new FileInfo(entry);
            if (fileInfo.Length <= 0)
            {
                result.FileErrors.Add($"Empty .ds file (0 bytes): {entry}");
            }
        }

        return result;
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

        return string.Compare(leftPath, rightPath, StringComparison.OrdinalIgnoreCase);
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
        Console.WriteLine("  path      Folder to scan for .sfi files. Default: current directory.");
        Console.WriteLine();
        Console.WriteLine("On Windows you can also drop a folder on fixsfi.exe in Explorer.");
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
}
