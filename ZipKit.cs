#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Registry = Microsoft.Win32.Registry;
using RegistryValueKind = Microsoft.Win32.RegistryValueKind;
using RegistryValueOptions = Microsoft.Win32.RegistryValueOptions;

namespace ZipKit;

internal static partial class Program
{
    private static readonly string ExecutablePath = GetExecutablePath();

    private static readonly string[] Formats = [".zip", ".7z", ".rar", ".tar", ".gz", ".bz2", ".xz"];
    private static readonly string[] ArchiveSuffixes = [".tar.gz", ".tar.bz2", ".tar.xz"];
    private static readonly string Engine = Path.Combine(AppContext.BaseDirectory, @"engine\x64\7za.exe");

    private static readonly string
        RarEngine = Path.Combine(AppContext.BaseDirectory, @"engine\rar\7z.exe");

    private static string GetExecutablePath()
    {
        string? path = Environment.ProcessPath;
        return path != null && !string.Equals(Path.GetFileName(path), "dotnet.exe", StringComparison.OrdinalIgnoreCase)
            ? path
            : Path.Combine(AppContext.BaseDirectory, "ZipKit.exe");
    }

    private sealed class CompressionVerb(string id, string action, string title, string classId)
    {
        public readonly string Id = id, Action = action, Title = title;
        public readonly Guid ClassId = new(classId);

        public string VerbKey => @"Software\Classes\AllFilesystemObjects\shell\NuriZip." + Id;
        public string ClassKey => @"Software\Classes\CLSID\" + ClassId.ToString("B");
        public string Server => Quote(ExecutablePath) + " --drop-server " + Action;
    }

    private static readonly CompressionVerb[] CompressionVerbs =
    [
        new("Zip", "zip", "ZIP으로 압축하기 (집킷)", "74D872CC-68F4-4B09-9951-4F18624C0041"),
        new("7z", "7z", "7z로 압축하기 (집킷)", "07A1EEDF-35AE-4CD0-86D5-D8DBCEF7D1A3"),
        new("Options", "compress-options", "ZipKit으로 압축하기 (옵션 선택)",
            "859EA4BB-D79A-41E9-9B3B-EAAE12A31761")
    ];

    private static readonly CompressionVerb LegacySplitVerb =
        new("Split", "compress-split", "", "6C50FB79-9BBE-47F1-9DE5-80A6BA97AE35");

    private static int CompressSelection(string action, string[] paths)
    {
        CompressionOptions options;
        if (action is "compress-options" or "compress-split")
        {
            using var dialog = new CompressionDialog(paths[0], action == "compress-split", paths);
            if (dialog.ShowDialog() != DialogResult.OK || dialog.Options == null) return 0;
            options = dialog.Options;
        }
        else
        {
            options = new CompressionOptions(action)
            {
                Level = UserPreferences.Load(UserPreferences.SettingsPath).CompressionLevel
            };
        }

        options.Sources = paths;
        using var progress = new ProgressWindow(options.Format, paths[0], compression: options);
        Application.Run(progress);
        return progress.ExitCode;
    }

    private static void RegisterCompressionVerb(CompressionVerb verb, bool install)
    {
        if (install)
        {
            using (var server = Registry.CurrentUser.CreateSubKey(verb.ClassKey + @"\LocalServer32"))
            {
                server.SetValue("", verb.Server);
                server.SetValue("ServerExecutable", ExecutablePath);
            }

            using (var key = Registry.CurrentUser.CreateSubKey(verb.VerbKey))
            {
                key.SetValue("MUIVerb", verb.Title);
                key.SetValue("Icon", ExecutablePath + ",0");
                key.SetValue("MultiSelectModel", "Player");
                key.SetValue("NeverDefault", "");
                using (var target = key.CreateSubKey("DropTarget"))
                    target.SetValue("Clsid", verb.ClassId.ToString("B"));
            }
        }
        else
        {
            Registry.CurrentUser.DeleteSubKeyTree(verb.VerbKey, false);
            Registry.CurrentUser.DeleteSubKeyTree(verb.ClassKey, false);
        }

        foreach (string kind in new[] { "*", "Directory" })
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\Classes\" + kind + @"\shell\NuriZip." + verb.Id, false);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        switch (args.Length)
        {
            case 1 when args[0] == "--install" || args[0] == "--uninstall":
                try
                {
                    Register(args[0] == "--install");
                    return 0;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "집킷");
                    return 1;
                }

            case 1 when File.Exists(args[0]):
            {
                using var browser = new ArchiveWindow(args[0]);
                Application.Run(browser);
                return 0;
            }
            case 1 when args[0] == "--browse":
            {
                using var picker = ArchivePicker();
                if (picker.ShowDialog() != DialogResult.OK) return 0;
                using var browser = new ArchiveWindow(picker.FileName);
                Application.Run(browser);

                return 0;
            }
        }

        switch (args.Length)
        {
            case >= 2 when args[0] == "--drop-server":
            {
                var verb = CompressionVerbs.FirstOrDefault(item => item.Action == args[1]);
                if (verb == null) return 1;
                try
                {
                    string[]? paths = ExplorerSelection.Receive(verb.ClassId);
                    return paths == null ? 1 : CompressSelection(verb.Action, paths);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "집킷 · 압축하기");
                    return 1;
                }
            }
            case >= 2 when args[0] == "compress-options" || args[0] == "compress-split":
                try
                {
                    return CompressSelection(args[0], [.. args.Skip(1)]);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "집킷 · 압축 옵션");
                    return 1;
                }
        }

        bool quiet = args is [_, _, "--quiet"];
        if ((args.Length == 2 || quiet) && new[] { "zip", "7z", "extract" }.Contains(args[0]))
        {
            if (quiet)
            {
                try
                {
                    Work(args[0], args[1], delegate { }, CancellationToken.None);
                    return 0;
                }
                catch
                {
                    return 1;
                }
            }

            using var window = new ProgressWindow(args[0], args[1]);
            Application.Run(window);
            return window.ExitCode;
        }

        using var settings = new SettingsWindow(PrepareIntegration());
        Application.Run(settings);
        return 0;
    }

    private static bool HasLegacySplitRegistration()
    {
        foreach (string path in new[]
                 {
                     LegacySplitVerb.VerbKey, LegacySplitVerb.ClassKey,
                     @"Software\Classes\*\shell\NuriZip.Split", @"Software\Classes\Directory\shell\NuriZip.Split"
                 })
        {
            using var key = Registry.CurrentUser.OpenSubKey(path);
            if (key != null)
                return true;
        }

        return false;
    }

    private static bool IntegrationReady()
    {
        if (HasLegacySplitRegistration()) return false;
        string executable = Quote(ExecutablePath);
        const string classes = @"Software\Classes\";
        if (CompressionVerbs.Any(verb => !HasRegistration(verb.VerbKey, "MultiSelectModel", "Player") ||
                                         !HasRegistration(verb.VerbKey + @"\DropTarget", "Clsid",
                                             verb.ClassId.ToString("B")) ||
                                         !HasRegistration(verb.ClassKey + @"\LocalServer32", "", verb.Server)))
            return false;

        const string capabilities = @"Software\NuriZip\Capabilities";
        if (!HasRegistration(@"Software\RegisteredApplications", "NuriZip", capabilities)) return false;

        return !(from extension in Formats
            let progId = "NuriZip.Archive" + extension
            where !HasRegistration(classes + @"SystemFileAssociations\" + extension + @"\shell\NuriZip.Extract\command",
                      "", executable + " extract \"%1\"") ||
                  !HasRegistration(classes + extension + @"\DefaultIcon", "", ExecutablePath + ",0") ||
                  !HasRegistration(classes + progId + @"\shell\open\command", "", executable + " \"%1\"") ||
                  !HasRegistration(capabilities + @"\FileAssociations", extension, progId)
            select extension).Any();
    }

    private static bool HasRegistration(string path, string name, string expected)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key != null &&
               string.Equals(key.GetValue(name) as string, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static string PrepareIntegration(bool force = false)
    {
        try
        {
            if (force || !IntegrationReady()) Register(true);
            return "탐색기 메뉴와 아이콘 등록됨";
        }
        catch (Exception ex)
        {
            return "탐색기 등록 실패 · " + ex.Message;
        }
    }

    private static void Register(bool install)
    {
        foreach (var verb in CompressionVerbs) RegisterCompressionVerb(verb, install);
        RegisterCompressionVerb(LegacySplitVerb, false);
        foreach (string ext in Formats)
        {
            Verb(@"SystemFileAssociations\" + ext, "Extract", "알아서 압축 풀기 (집킷)", "extract", install);
            RegisterArchiveIcons(ext, install);
        }

        RegisterViewer(install);
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    [LibraryImport("shell32.dll")]
    private static partial void SHChangeNotify(int eventId, uint flags, IntPtr first, IntPtr second);

    private static void Verb(string kind, string id, string title, string action, bool install)
    {
        string path = @"Software\Classes\" + kind + @"\shell\NuriZip." + id;
        if (!install)
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, false);
            return;
        }

        using var key = Registry.CurrentUser.CreateSubKey(path);
        key.SetValue("MUIVerb", title);
        key.SetValue("Icon", ExecutablePath + ",0");
        key.SetValue("MultiSelectModel", "Single");
        using var command = key.CreateSubKey("command");
        command.SetValue("", Quote(ExecutablePath) + " " + action + " \"%1\"");
    }

    private static void RegisterViewer(bool install)
    {
        const string classes = @"Software\Classes\";
        const string capabilities = @"Software\NuriZip\Capabilities";
        using (var registered = install
                   ? Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications")
                   : Registry.CurrentUser.OpenSubKey(@"Software\RegisteredApplications", true))
        {
            if (registered != null)
            {
                if (install) registered.SetValue("NuriZip", capabilities);
                else registered.DeleteValue("NuriZip", false);
            }
        }

        if (install)
        {
            using var app = Registry.CurrentUser.CreateSubKey(capabilities);
            app.SetValue("ApplicationName", "집킷");
            app.SetValue("ApplicationDescription", "압축 파일의 내용을 보고 파일을 풉니다.");
            app.SetValue("ApplicationIcon", ExecutablePath + ",0");
        }

        foreach (string extension in Formats)
        {
            string progId = "NuriZip.Archive" + extension;
            string openWith = classes + extension + @"\OpenWithProgids";
            using (var choices = install
                       ? Registry.CurrentUser.CreateSubKey(openWith)
                       : Registry.CurrentUser.OpenSubKey(openWith, true))
            {
                if (choices != null)
                {
                    if (install) choices.SetValue(progId, "", RegistryValueKind.String);
                    else choices.DeleteValue(progId, false);
                }
            }

            if (!install)
            {
                Registry.CurrentUser.DeleteSubKeyTree(classes + progId, false);
                continue;
            }

            using (var associations = Registry.CurrentUser.CreateSubKey(capabilities + @"\FileAssociations"))
                associations.SetValue(extension, progId);
            using (var icon = Registry.CurrentUser.CreateSubKey(classes + progId + @"\DefaultIcon"))
                icon.SetValue("", ExecutablePath + ",0");
            using (var verb = Registry.CurrentUser.CreateSubKey(classes + progId + @"\shell\open\command"))
                verb.SetValue("", Quote(ExecutablePath) + " \"%1\"");
            using (var type = Registry.CurrentUser.OpenSubKey(classes + progId, true))
                type?.SetValue("", extension[1..].ToUpperInvariant() + " 압축 파일");
        }

        if (!install) Registry.CurrentUser.DeleteSubKeyTree(capabilities, false);
    }

    private static void RegisterArchiveIcons(string extension, bool install)
    {
        SetArchiveIcon(extension, install);

        // Bandizip registers a separate ProgID for each of these extensions.
        // Windows can use its icon in preference to the extension's icon.
        string bandizipId = "Bandizip" + extension;
        if (!install)
        {
            SetArchiveIcon(bandizipId, false);
            return;
        }

        string choicePath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\" + extension +
                            @"\UserChoice";
        using var choice = Registry.CurrentUser.OpenSubKey(choicePath);
        using var association = Registry.ClassesRoot.OpenSubKey(extension);
        string? id = choice?.GetValue("ProgId") as string;
        if (string.IsNullOrEmpty(id) && association != null) id = association.GetValue("") as string;
        if (string.Equals(id, bandizipId, StringComparison.OrdinalIgnoreCase))
            SetArchiveIcon(bandizipId, true);
    }

    private static void SetArchiveIcon(string fileType, bool install)
    {
        const string appliedName = "NuriZip.AppliedIcon";
        const string backupName = "NuriZip.PreviousIcon";
        string keyPath = @"Software\Classes\" + fileType + @"\DefaultIcon";
        using (var key = install
                   ? Registry.CurrentUser.CreateSubKey(keyPath)
                   : Registry.CurrentUser.OpenSubKey(keyPath, true))
        {
            if (key == null) return;
            const RegistryValueOptions raw = RegistryValueOptions.DoNotExpandEnvironmentNames;
            object? current = key.GetValue("", null, raw);
            string? applied = key.GetValue(appliedName) as string;
            if (install)
            {
                if (applied == null || !Equals(current, applied))
                {
                    if (current == null) key.DeleteValue(backupName, false);
                    else key.SetValue(backupName, current, key.GetValueKind(""));
                }

                string icon = ExecutablePath + ",0";
                key.SetValue(appliedName, icon, RegistryValueKind.String);
                key.SetValue("", icon, RegistryValueKind.String);
                return;
            }

            if (applied == null) return;
            if (Equals(current, applied))
            {
                object? previous = key.GetValue(backupName, null, raw);
                if (previous == null) key.DeleteValue("", false);
                else key.SetValue("", previous, key.GetValueKind(backupName));
            }

            key.DeleteValue(appliedName, false);
            key.DeleteValue(backupName, false);
        }

        using (var key = Registry.CurrentUser.OpenSubKey(keyPath))
        {
            if (key is not { ValueCount: 0 } || key.SubKeyCount != 0) return;
        }

        Registry.CurrentUser.DeleteSubKey(keyPath, false);
    }

    private static string Quote(string value)
    {
        return "\"" + MyRegex.Replace(value, m =>
            new string('\\', m.Groups[1].Length * 2 + (m.Groups[2].Length > 0 ? 1 : 0)) + m.Groups[2].Value) + "\"";
    }

    [GeneratedRegex(@"^(?<stem>.+)\.part(?<number>[0-9]+)\.rar$", RegexOptions.IgnoreCase)]
    private static partial Regex RarPartName { get; }

    [GeneratedRegex(@"^\.r[0-9]{2}$", RegexOptions.IgnoreCase)]
    private static partial Regex LegacyRarVolume { get; }

    private static string FirstRarVolume(string path)
    {
        if (LegacyRarVolume.IsMatch(Path.GetExtension(path)))
        {
            string first = Path.ChangeExtension(path, ".rar");
            return File.Exists(first) ? first : path;
        }

        var part = RarPartName.Match(Path.GetFileName(path));
        if (!part.Success) return path;

        string stem = part.Groups["stem"].Value;
        string parent = Path.GetDirectoryName(path) ?? "";
        string firstVolume =
            Path.Combine(parent, stem + ".part" + "1".PadLeft(part.Groups["number"].Length, '0') + ".rar");
        if (File.Exists(firstVolume)) return firstVolume;
        string unpadded = Path.Combine(parent, stem + ".part1.rar");
        return File.Exists(unpadded) ? unpadded : path;
    }

    private static string ParentDirectory(string path)
    {
        return Path.GetDirectoryName(path) ?? throw new IOException("상위 폴더를 찾을 수 없습니다. " + path);
    }

    private static string ArchiveEngine(string path)
    {
        string extension = Path.GetExtension(path);
        return string.Equals(extension, ".rar", StringComparison.OrdinalIgnoreCase) ||
               LegacyRarVolume.IsMatch(extension)
            ? RarEngine
            : Engine;
    }

    private static string Run(string directory, string[] args, Action<int> progress, CancellationToken token,
        string? password = null, string? executable = null)
    {
        token.ThrowIfCancellationRequested();
        string engine = executable ?? (args[0] == "a" ? Engine : ArchiveEngine(args[^1]));
        if (!File.Exists(engine)) throw new FileNotFoundException("검사 또는 압축 엔진을 찾을 수 없습니다.", engine);
        var settings = new ProcessStartInfo(engine, string.Join(" ", args.Select(Quote)))
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using var process = Process.Start(settings)
            ?? throw new IOException("압축 엔진을 시작하지 못했습니다. " + engine);
        using (token.Register(CancelEngine, process))
        {
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var errorReader = process.StandardError;
            var stderr = Task.Factory.StartNew(() => ReadEngineErrors(errorReader, progress),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                if (password != null)
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(password + "\n");
                    try
                    {
                        process.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    }
                    finally
                    {
                        Array.Clear(bytes, 0, bytes.Length);
                    }
                }
            }
            catch (IOException)
            {
                /* The engine may exit before reading stdin. */
            }
            finally
            {
                process.StandardInput.Close();
            }

            process.WaitForExit();
            string output = stdout.GetAwaiter().GetResult();
            string errorsText = stderr.GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (process.ExitCode != 0 && executable != null)
            {
                string details = (output + "\n" + errorsText).Trim();
                if (details.Length > 1200) details = details[^1200..];
                throw new IOException("Windows Defender가 위협을 발견했거나 검사를 완료하지 못했습니다. (코드 " +
                                      process.ExitCode + ")\n" + details);
            }

            if (process.ExitCode != 0 && (MyRegex1.IsMatch(errorsText) ||
                                          MyRegex2.IsMatch(output)))
                throw new ArchivePasswordException();
            return process.ExitCode != 0
                ? throw new IOException("7-Zip 작업 실패 (코드 " + process.ExitCode + ").\n" + errorsText)
                : output;
        }
    }

    private static void CancelEngine(object? state)
    {
        if (state is not Process process) return;
        try
        {
            if (!process.HasExited) process.Kill();
        }
        catch (InvalidOperationException)
        {
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }

    private static string ReadEngineErrors(StreamReader reader, Action<int> progress)
    {
        var errors = new StringBuilder();
        var line = new StringBuilder();
        int ch;
        int lastPercent = -1;
        while ((ch = reader.Read()) >= 0)
        {
            if (ch is '\b' or '\n' or '\r')
            {
                if (line.Length == 0) continue;
                string value = line.ToString().Trim();
                var match = MyRegex3.Match(value);
                if (match.Success)
                {
                    int percent = int.Parse(match.Groups[1].Value);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress(percent);
                    }
                }
                else if (value.Length > 0 && errors.Length < 4096) errors.AppendLine(value);

                line.Clear();
            }
            else if (line.Length < 4096) line.Append((char)ch);
        }

        return errors.Append(line).ToString().Trim();
    }

    private static IEnumerable<string> UniquePaths(string parent, string name, bool folder)
    {
        string extension = folder ? "" : Path.GetExtension(name);
        string stem = name[..^extension.Length];
        yield return Path.Combine(parent, name);
        for (long n = 2; n <= int.MaxValue; n++) yield return Path.Combine(parent, stem + " (" + n + ")" + extension);
    }

    private static string MoveUnique(string source, string parent, string name, bool folder)
    {
        foreach (string target in UniquePaths(parent, name, folder))
        {
            if (File.Exists(target) || Directory.Exists(target)) continue;
            try
            {
                if (folder) Directory.Move(source, target);
                else File.Move(source, target);
                return target;
            }
            catch (IOException)
            {
                if (!File.Exists(target) && !Directory.Exists(target)) throw;
            }
        }

        throw new IOException("결과를 저장할 수 없습니다.");
    }

    private static void VerifyExtractedTree(string directory, CancellationToken token)
    {
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(directory));
        while (pending.Count > 0)
        {
            foreach (FileSystemInfo entry in pending.Pop().EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("링크가 포함된 압축 파일입니다.");
                if (entry is DirectoryInfo child) pending.Push(child);
            }
        }
    }

    private static string ArchiveStem(string name)
    {
        var splitArchive = MyRegex4.Match(name);
        if (splitArchive.Success) return splitArchive.Groups[1].Value;
        var rarPart = RarPartName.Match(name);
        if (rarPart.Success) return rarPart.Groups["stem"].Value;
        string? suffix = ArchiveSuffixes.FirstOrDefault(x => name.EndsWith(x, StringComparison.OrdinalIgnoreCase));
        string stem = suffix == null
            ? Path.GetFileNameWithoutExtension(name)
            : name[..^suffix.Length];
        return string.IsNullOrWhiteSpace(stem) ? "압축 해제" : stem;
    }

    private sealed class ArchivePasswordException : IOException;

    private static bool NeedsPassword(string input, CancellationToken token)
    {
        string path = FirstRarVolume(Path.GetFullPath(input));
        try
        {
            string listing = Run(ParentDirectory(path),
                ["l", "-slt", "-sccUTF-8", "-bsp0", "--", path], delegate { }, token);
            return MyRegex5.IsMatch(listing);
        }
        catch (ArchivePasswordException)
        {
            return true;
        }
    }

    private const int ScanningArchive = -1;
    private const int ScanningExtractedFiles = -2;

    private static string FindDefender()
    {
        string platform = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            @"Microsoft\Windows Defender\Platform");
        if (Directory.Exists(platform))
        {
            string current = Path.Combine(platform, "CurrentVersion", "MpCmdRun.exe");
            if (File.Exists(current)) return current;

            string? latest = Directory.EnumerateDirectories(platform)
                .Select(path => new { Path = path, Version = Path.GetFileName(path).Split('-')[0] })
                .Where(candidate => DefenderPlatformVersion.IsMatch(candidate.Version))
                .OrderByDescending(candidate => new Version(candidate.Version))
                .Select(candidate => Path.Combine(candidate.Path, "MpCmdRun.exe"))
                .FirstOrDefault(File.Exists);
            if (latest != null) return latest;
        }

        string fallback = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            @"Windows Defender\MpCmdRun.exe");
        return File.Exists(fallback) ? fallback : throw new IOException("Windows Defender 검사 프로그램을 찾을 수 없습니다.");
    }

    private static void ScanWithDefender(string scanner, string path, CancellationToken token)
    {
        Run(ParentDirectory(scanner),
            ["-Scan", "-ScanType", "3", "-File", path, "-DisableRemediation"],
            delegate { }, token, executable: scanner);
    }

    private static bool VolumeDestinationExists(string destination)
    {
        if (File.Exists(destination) || Directory.Exists(destination)) return true;
        string folder = ParentDirectory(destination);
        string prefix = Path.GetFileName(destination) + ".";
        return Directory.EnumerateFileSystemEntries(folder, prefix + "*")
            .Select(Path.GetFileName)
            .Any(name => name != null && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                         name.Length > prefix.Length && name[prefix.Length..].All(c => c is >= '0' and <= '9'));
    }

    private static string PublishVolumes(string draft, string destination, CancellationToken token)
    {
        const string firstSuffix = ".001";
        string[] volumes =
        [
            .. Directory.GetFiles(ParentDirectory(draft), Path.GetFileName(draft) + ".*")
                .OrderBy(path => int.Parse(Path.GetExtension(path)[1..]))
        ];
        if (volumes.Length == 0 || !volumes[0].EndsWith(firstSuffix, StringComparison.Ordinal))
            throw new IOException("분할 압축의 첫 번째 파일을 찾을 수 없습니다.");

        foreach (string candidate in UniquePaths(ParentDirectory(destination), Path.GetFileName(destination),
                     false))
        {
            token.ThrowIfCancellationRequested();
            if (VolumeDestinationExists(candidate)) continue;

            var moved = new Stack<KeyValuePair<string, string>>();
            try
            {
                // Publish the first volume last so it is only visible when the set is complete.
                for (int index = volumes.Length - 1; index >= 0; index--)
                {
                    token.ThrowIfCancellationRequested();
                    string target = candidate + Path.GetExtension(volumes[index]);
                    File.Move(volumes[index], target);
                    moved.Push(new KeyValuePair<string, string>(target, volumes[index]));
                }

                return candidate + firstSuffix;
            }
            catch
            {
                while (moved.Count > 0)
                {
                    var volume = moved.Pop();
                    File.Move(volume.Key, volume.Value);
                }

                throw;
            }
        }

        throw new IOException("분할 압축 파일을 저장할 수 없습니다.");
    }

    private sealed class CompressionOptions(string format)
    {
        public readonly string Format = format;
        public string[]? Sources;
        public string? Destination;
        public int Level;
        public string? Password;
        public bool EncryptNames;
        public long VolumeBytes;
    }

    private static string DefaultArchivePath(string source, string format, int itemCount = 1)
    {
        string path = Path.GetFullPath(source);
        string? parent = Path.GetDirectoryName(path);
        string name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name)) throw new IOException("파일 또는 폴더를 선택하세요.");
        string stem = itemCount > 1 ? "선택한 항목" : Directory.Exists(path) ? name : Path.GetFileNameWithoutExtension(name);
        return Path.Combine(parent, (string.IsNullOrWhiteSpace(stem) ? name : stem) + "." + format);
    }

    private static string? CommonSourceDirectory(string[] sources)
    {
        string? parent = Path.GetDirectoryName(sources[0]);
        while (!string.IsNullOrEmpty(parent))
        {
            string prefix = parent.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (sources.All(path => path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return parent;
            parent = Path.GetDirectoryName(parent);
        }

        return null;
    }

    private static bool IsZipPassword(string password)
    {
        return password.All(character => character is >= ' ' and <= '~');
    }

    private static string CreateArchive(string input, CompressionOptions options, Action<int> progress,
        CancellationToken token)
    {
        string[] sources =
        [
            .. (options.Sources ?? [input]).Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
        ];
        string source = sources[0];
        string destination = options.Destination ?? DefaultArchivePath(source, options.Format, sources.Length);
        string parent = ParentDirectory(destination);
        if (!Directory.Exists(parent)) throw new IOException("저장할 폴더가 없습니다.");
        if (sources.Any(path => Directory.Exists(path) && destination.StartsWith(
                path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase)))
            throw new IOException("압축할 폴더 밖에 저장 위치를 지정하세요.");
        if (options is { Format: "zip", Password: not null } && !IsZipPassword(options.Password))
            throw new IOException("ZIP 암호는 영문, 숫자, 공백 및 기본 특수문자로 입력하세요.");

        token.ThrowIfCancellationRequested();
        string stage = Path.Combine(parent, ".zipkit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string draft = Path.Combine(stage, "archive." + options.Format);
            var args = new List<string>
            {
                "a", "-t" + options.Format, "-mx=" + options.Level,
                "-mmt=on", "-sccUTF-8", "-bso0", "-bsp2", "-y"
            };
            if (!string.IsNullOrEmpty(options.Password))
            {
                args.Add("-p");
                switch (options.Format)
                {
                    case "zip":
                        args.Add("-mem=AES256");
                        break;
                    case "7z" when options.EncryptNames:
                        args.Add("-mhe=on");
                        break;
                }
            }

            if (options.VolumeBytes > 0)
                args.Add("-v" + options.VolumeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + "b");
            string? workingDirectory = CommonSourceDirectory(sources);
            if (sources.Length == 1)
            {
                args.AddRange(["--", draft, @".\" + Path.GetFileName(source)]);
            }
            else
            {
                string list = Path.Combine(stage, "selection.txt");
                string? prefix = workingDirectory == null
                    ? null
                    : workingDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                File.WriteAllLines(list,
                    sources.Select(path => prefix == null ? path : @".\" + path[prefix.Length..]),
                    new UTF8Encoding(false));
                args.AddRange(["-scsUTF-8", "-i@" + list, "--", draft]);
            }

            Run(workingDirectory ?? ParentDirectory(source), [.. args], progress, token, options.Password);
            token.ThrowIfCancellationRequested();
            return options.VolumeBytes > 0
                ? PublishVolumes(draft, destination, token)
                : MoveUnique(draft, parent, Path.GetFileName(destination), false);
        }
        finally
        {
            Directory.Delete(stage, true);
        }
    }

    private static string Work(string action, string input, Action<int> progress, CancellationToken token,
        string? password = null)
    {
        if (action != "extract")
        {
            int level = UserPreferences.Load(UserPreferences.SettingsPath).CompressionLevel;
            return CreateArchive(input, new CompressionOptions(action) { Level = level }, progress, token);
        }

        string path = FirstRarVolume(Path.GetFullPath(input));
        string? parent = Path.GetDirectoryName(path);
        string name = Path.GetFileName(path);
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(name)) throw new IOException("파일 또는 폴더를 선택하세요.");
        progress(ScanningArchive);
        string scanner = FindDefender();
        ScanWithDefender(scanner, path, token);

        string stage = Path.Combine(parent, ".zipkit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            string unpacked = Path.Combine(stage, "data");
            Directory.CreateDirectory(unpacked);
            var arguments = new List<string>
            {
                "x", "-o" + unpacked, "-sccUTF-8", "-bso0", "-bsp2",
                "-y", "-snl-", "-snh-",
                "--",
                path
            };
            Run(parent, [.. arguments], progress, token, password);
            VerifyExtractedTree(unpacked, token);
            progress(ScanningExtractedFiles);
            ScanWithDefender(scanner, unpacked, token);
            var roots = Directory.GetFileSystemEntries(unpacked);
            token.ThrowIfCancellationRequested();
            return roots.Length != 1
                ? MoveUnique(unpacked, parent, ArchiveStem(name), true)
                : MoveUnique(roots[0], parent, Path.GetFileName(roots[0]), Directory.Exists(roots[0]));
        }
        finally
        {
            Directory.Delete(stage, true);
        }
    }

    private sealed class ArchiveOriginal(FileInfo file)
    {
        public readonly string Path = file.FullName;
        private readonly long length = file.Length;
        private readonly DateTime created = file.CreationTimeUtc, modified = file.LastWriteTimeUtc;

        public bool IsUnchanged()
        {
            var file = new FileInfo(Path);
            return file.Exists && (file.Attributes & FileAttributes.ReparsePoint) == 0
                               && file.Length == length && file.CreationTimeUtc == created &&
                               file.LastWriteTimeUtc == modified;
        }
    }

    private static ArchiveOriginal[] PlanOriginalRemoval(string input, string? password, CancellationToken token)
    {
        string path = FirstRarVolume(Path.GetFullPath(input));
        string? root = Path.GetPathRoot(path);
        if (string.IsNullOrEmpty(root) || new DriveInfo(root).DriveType != DriveType.Fixed)
            return [];

        string listing = ListArchive(path, password, token);
        int entriesStart = listing.IndexOf("\n----------", StringComparison.Ordinal);
        string header = entriesStart >= 0 ? listing[..entriesStart] : listing;
        var volumes = MyRegex7.Match(header);
        string[] paths = [path];
        long total = -1;
        if (volumes.Success)
        {
            if (!int.TryParse(volumes.Groups[1].Value, out var count) || count < 1 || count > 100000)
                return [];
            if (count > 1)
            {
                var size = MyRegex8.Match(header);
                if (!size.Success || !long.TryParse(size.Groups[1].Value, out total))
                    return [];
                paths = OriginalVolumePaths(path, count);
            }
        }
        else if (MyRegex9.IsMatch(header)) return [];

        var files = paths.Select(name => new FileInfo(name)).ToArray();
        if (files.Any(file => !file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0) ||
            (total >= 0 && files.Sum(file => file.Length) != total)) return [];
        return [.. files.Select(file => new ArchiveOriginal(file))];
    }

    private static string[] OriginalVolumePaths(string path, int count)
    {
        string ext = Path.GetExtension(path);
        string stem = path[..^ext.Length];
        if (MyRegex10.IsMatch(ext))
            return [.. Enumerable.Range(1, count).Select(n => stem + "." + n.ToString("D" + (ext.Length - 1)))];

        if (string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase) ||
            MyRegex11.IsMatch(ext))
            return
            [
                .. Enumerable.Range(1, count - 1).Select(n => stem + ".z" + n.ToString("D2")),
                stem + ".zip"
            ];

        var part = RarPartName.Match(Path.GetFileName(path));
        if (part.Success)
        {
            string prefix = Path.Combine(ParentDirectory(path), part.Groups["stem"].Value + ".part");
            int digits = part.Groups["number"].Length;
            return [.. Enumerable.Range(1, count).Select(n => prefix + n.ToString("D" + digits) + ".rar")];
        }

        if (string.Equals(ext, ".rar", StringComparison.OrdinalIgnoreCase) && count <= 901)
            return
            [
                path, .. Enumerable.Range(0, count - 1)
                    .Select(n => stem + "." + (char)('r' + n / 100) + (n % 100).ToString("D2"))
            ];

        return [];
    }

    private static string RecycleOriginals(ArchiveOriginal[]? originals)
    {
        try
        {
            if (originals == null || originals.Length == 0 || originals.Any(file => !file.IsUnchanged()))
                return "원본 파일을 확인할 수 없어 그대로 두었습니다.";
            foreach (var original in originals)
            {
                if (!original.IsUnchanged()) return "원본 파일이 변경되어 휴지통 이동을 중단했습니다.";
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(original.Path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }

            return "";
        }
        catch (Exception ex)
        {
            return "원본 파일을 휴지통으로 보내지 못했습니다. " + ex.Message;
        }
    }

    private sealed class UserPreferences
    {
        public static readonly string SettingsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZipKit", "settings.txt");

        public int CompressionLevel = 3;
        public bool OpenResultFolder;
        public bool RecycleOnExtract;

        public static UserPreferences Load(string path)
        {
            var preferences = new UserPreferences();
            try
            {
                foreach (string line in File.ReadLines(path))
                {
                    var pair = line.Split(['='], 2);
                    if (pair.Length != 2) continue;
                    if (pair[0] == "CompressionLevel" && int.TryParse(pair[1], out var level)
                                                      && level is 1 or 3 or 7)
                        preferences.CompressionLevel = level;
                    else if (pair[0] == "OpenResultFolder" && bool.TryParse(pair[1], out var enabled))
                        preferences.OpenResultFolder = enabled;
                    else if (pair[0] == "RecycleOnExtract" && bool.TryParse(pair[1], out enabled))
                        preferences.RecycleOnExtract = enabled;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            return preferences;
        }

        public void Save(string path)
        {
            Directory.CreateDirectory(ParentDirectory(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(temporary, [
                    "CompressionLevel=" + CompressionLevel,
                    "OpenResultFolder=" + OpenResultFolder, "RecycleOnExtract=" + RecycleOnExtract
                ], Encoding.UTF8);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }
    }

    private sealed class CompressionDialog : Form
    {
        private readonly ComboBox format = new()
        {
            Bounds = new Rectangle(149, 78, 214, 28),
            DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "압축 형식"
        };

        private readonly ComboBox level = new()
        {
            Bounds = new Rectangle(149, 120, 214, 28),
            DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "압축 수준"
        };

        private readonly TextBox destination = new()
        {
            Bounds = new Rectangle(149, 162, 268, 26),
            ReadOnly = true, AccessibleName = "저장 경로"
        };

        private readonly CheckBox usePassword = new() { Bounds = new Rectangle(28, 212, 450, 28), Text = "암호 설정" };

        private readonly TextBox password = new()
        {
            Bounds = new Rectangle(149, 252, 214, 26),
            UseSystemPasswordChar = true, MaxLength = 250, AccessibleName = "암호"
        };

        private readonly TextBox confirmation = new()
        {
            Bounds = new Rectangle(149, 290, 214, 26),
            UseSystemPasswordChar = true, MaxLength = 250, AccessibleName = "암호 확인"
        };

        private readonly CheckBox showPassword = new() { Bounds = new Rectangle(375, 249, 139, 28), Text = "암호 표시" };

        private readonly CheckBox encryptNames = new()
        {
            Bounds = new Rectangle(149, 326, 365, 28),
            Text = "파일 이름도 암호화", Checked = true
        };

        private readonly CheckBox split = new() { Bounds = new Rectangle(28, 359, 115, 29), Text = "분할 압축" };

        private readonly NumericUpDown volumeSize = new()
        {
            Bounds = new Rectangle(149, 361, 108, 27),
            Minimum = 1, Maximum = 1048576, Value = 100, ThousandsSeparator = true, AccessibleName = "조각당 크기"
        };

        private readonly ComboBox volumeUnit = new()
        {
            Bounds = new Rectangle(267, 359, 96, 28),
            DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "분할 단위"
        };

        private readonly Label hint = Caption("", new Rectangle(28, 412, 486, 28));
        private string? destinationOverride;

        public CompressionOptions? Options { get; private set; }

        private string Format => format.SelectedIndex == 1 ? "7z" : "zip";

        public CompressionDialog(string source, bool splitByDefault = false, string[]? sources = null)
        {
            Text = splitByDefault ? "집킷 · 분할 압축" : "집킷 · 압축 옵션";
            Style(this, new Size(542, 514));
            OpenInFront(this);
            StartPosition = FormStartPosition.CenterScreen;
            Controls.Add(Caption(splitByDefault ? "분할 압축" : "압축 옵션", new Rectangle(28, 17, 486, 35), true));
            Controls.Add(Caption("압축 형식", new Rectangle(28, 82, 115, 25)));
            Controls.Add(Caption("압축 수준", new Rectangle(28, 124, 115, 25)));
            Controls.Add(Caption("저장 경로", new Rectangle(28, 166, 115, 25)));
            Controls.Add(Caption("암호", new Rectangle(28, 252, 115, 25)));
            Controls.Add(Caption("암호 확인", new Rectangle(28, 290, 115, 25)));

            format.Items.AddRange("ZIP", "7z");
            format.SelectedIndex = 0;
            level.Items.AddRange("저장 (압축 안 함)", "빠르게", "기본", "높은 압축률", "최대 압축률");
            int defaultLevel = UserPreferences.Load(UserPreferences.SettingsPath).CompressionLevel;
            level.SelectedIndex = defaultLevel switch { 1 => 1, 7 => 3, _ => 2 };
            destination.Text = DefaultArchivePath(source, Format, sources?.Length ?? 1);
            var browse = ActionButton("찾아보기", new Rectangle(426, 158, 88, 34), false);
            var cancel = ActionButton("취소", new Rectangle(318, 459, 92, 35), false);
            var submit = ActionButton("압축 시작", new Rectangle(420, 459, 94, 35), true);
            Controls.AddRange(format, level, destination, browse, usePassword, password, confirmation, showPassword, encryptNames, split, volumeSize, volumeUnit, hint, cancel, submit);
            volumeUnit.Items.AddRange("KiB", "MiB", "GiB");
            volumeUnit.SelectedIndex = 1;
            split.Checked = splitByDefault;
            volumeSize.Enabled = volumeUnit.Enabled = split.Checked;
            split.CheckedChanged += delegate { volumeSize.Enabled = volumeUnit.Enabled = split.Checked; };

            format.SelectedIndexChanged += delegate
            {
                destination.Text = destinationOverride == null
                    ? DefaultArchivePath(source, Format, sources?.Length ?? 1)
                    : Path.ChangeExtension(destinationOverride, Format);
                RefreshPasswordOptions();
            };
            usePassword.CheckedChanged += delegate { RefreshPasswordOptions(); };
            showPassword.CheckedChanged += delegate
            {
                password.UseSystemPasswordChar = confirmation.UseSystemPasswordChar = !showPassword.Checked;
            };
            browse.Click += delegate
            {
                using var picker = new SaveFileDialog();
                picker.Title = "압축 파일 저장 위치";
                picker.Filter = Format.ToUpperInvariant() + " 압축 파일|*." + Format;
                picker.DefaultExt = Format;
                picker.InitialDirectory = Path.GetDirectoryName(destination.Text);
                picker.FileName = Path.GetFileName(destination.Text);
                picker.OverwritePrompt = false;
                if (picker.ShowDialog(this) == DialogResult.OK)
                    destination.Text = destinationOverride = Path.ChangeExtension(picker.FileName, Format);
            };
            cancel.DialogResult = DialogResult.Cancel;
            submit.Click += delegate
            {
                if (usePassword.Checked)
                {
                    if (password.TextLength == 0)
                    {
                        ShowInputError("암호를 입력하세요.", password);
                        return;
                    }

                    if (!string.Equals(password.Text, confirmation.Text, StringComparison.Ordinal))
                    {
                        ShowInputError("두 암호가 일치하지 않습니다.", confirmation);
                        return;
                    }

                    if (Format == "zip" && !IsZipPassword(password.Text))
                    {
                        ShowInputError("ZIP 암호는 영문, 숫자, 공백 및 기본 특수문자로 입력하세요.", password);
                        return;
                    }
                }

                Options = new CompressionOptions(Format)
                {
                    Destination = destination.Text,
                    Level = new[] { 0, 1, 3, 7, 9 }[level.SelectedIndex],
                    Password = usePassword.Checked ? password.Text : null,
                    EncryptNames = usePassword.Checked && Format == "7z" && encryptNames.Checked,
                    VolumeBytes = split.Checked
                        ? (long)volumeSize.Value * (1L << (10 * (volumeUnit.SelectedIndex + 1)))
                        : 0L
                };
                DialogResult = DialogResult.OK;
            };
            AcceptButton = submit;
            CancelButton = cancel;
            RefreshPasswordOptions();
        }

        private void RefreshPasswordOptions()
        {
            password.Enabled = confirmation.Enabled = showPassword.Enabled = usePassword.Checked;
            encryptNames.Enabled = usePassword.Checked && Format == "7z";
            hint.Text = usePassword.Checked
                ? Format == "zip"
                    ? "ZIP은 AES-256으로 암호화하며 인쇄 가능한 ASCII 암호를 사용합니다."
                    : "파일 이름을 암호화하면 목록을 열 때도 암호가 필요합니다."
                : "같은 이름의 압축 파일이 있으면 새 이름으로 저장합니다.";
        }

        private void ShowInputError(string message, Control field)
        {
            hint.Text = message;
            field.Focus();
        }
    }

    private sealed class SettingsWindow : Form
    {
        private readonly ComboBox compression = new()
        {
            Bounds = new Rectangle(180, 83, 278, 30),
            DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "압축 수준"
        };

        private readonly CheckBox openFolder = new()
        {
            Bounds = new Rectangle(28, 132, 430, 30),
            Text = "압축을 푼 뒤 결과 폴더 열기"
        };

        private readonly CheckBox recycle = new()
        {
            Bounds = new Rectangle(28, 169, 430, 30),
            Text = "압축 해제 후 원본 압축 파일을 휴지통으로 보내기"
        };

        private readonly Label registration = Caption("", new Rectangle(28, 253, 430, 27));
        private readonly ToolTip details = new();

        public SettingsWindow(string integrationStatus)
        {
            Text = "집킷 · 설정";
            Style(this, new Size(486, 407));
            StartPosition = FormStartPosition.CenterScreen;
            Controls.Add(Caption("집킷 설정", new Rectangle(27, 21, 430, 38), true));
            Controls.Add(Caption("압축 수준", new Rectangle(28, 86, 138, 24)));
            compression.Items.AddRange("빠르게", "기본", "높은 압축률");
            var preferences = UserPreferences.Load(UserPreferences.SettingsPath);
            compression.SelectedIndex = preferences.CompressionLevel switch { 1 => 0, 7 => 2, _ => 1 };
            openFolder.Checked = preferences.OpenResultFolder;
            recycle.Checked = preferences.RecycleOnExtract;
            Controls.AddRange(compression, openFolder, recycle);
            Controls.Add(Caption("해제와 보안 검사가 완료된 뒤 원본을 휴지통으로 보냅니다.",
                new Rectangle(49, 202, 409, 25)));
            SetIntegrationStatus(integrationStatus);
            Controls.Add(registration);

            var repair = ActionButton("탐색기 다시 등록", new Rectangle(28, 285, 149, 35), false);
            var defaults = ActionButton("기본 앱 설정", new Rectangle(187, 285, 119, 35), false);
            var browse = ActionButton("압축 파일 열기", new Rectangle(316, 285, 142, 35), false);
            var save = ActionButton("저장", new Rectangle(364, 350, 94, 36), true);
            repair.Click += delegate { SetIntegrationStatus(PrepareIntegration(true)); };
            defaults.Click += delegate
            {
                try
                {
                    using (Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=NuriZip")
                               { UseShellExecute = true }))
                    {
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, Text);
                }
            };
            browse.Click += delegate
            {
                using var picker = ArchivePicker();
                if (picker.ShowDialog(this) != DialogResult.OK) return;
                using var browser = new ArchiveWindow(picker.FileName);
                browser.ShowDialog(this);
            };
            save.Click += delegate
            {
                var value = new UserPreferences
                {
                    CompressionLevel = new[] { 1, 3, 7 }[compression.SelectedIndex],
                    OpenResultFolder = openFolder.Checked,
                    RecycleOnExtract = recycle.Checked
                };
                try
                {
                    value.Save(UserPreferences.SettingsPath);
                    Close();
                }
                catch (Exception ex)
                {
                    MessageBox.Show(this, ex.Message, "설정을 저장하지 못했습니다.");
                }
            };
            Controls.AddRange(repair, defaults, browse, save);
            AcceptButton = save;
        }

        private void SetIntegrationStatus(string text)
        {
            registration.Text = text;
            details.SetToolTip(registration, text);
        }
    }

    private static OpenFileDialog ArchivePicker()
    {
        return new OpenFileDialog
        {
            Title = "압축 파일 열기",
            Filter = "압축 파일|*.zip;*.7z;*.rar;*.r00;*.tar;*.gz;*.bz2;*.xz;*.001|모든 파일|*.*"
        };
    }

    private static readonly Color Accent = Color.FromArgb(12, 108, 109);
    private static readonly Color Ink = Color.FromArgb(24, 44, 58);
    private static readonly Color Muted = Color.FromArgb(74, 96, 108);
    private static readonly Icon BrandIcon = Icon.ExtractAssociatedIcon(ExecutablePath) ?? SystemIcons.Application;

    private static void OpenInFront(Form form)
    {
        form.TopMost = true;
        var foreground = new System.Windows.Forms.Timer { Interval = 600 };
        foreground.Tick += delegate
        {
            foreground.Stop();
            form.TopMost = false;
        };
        form.Shown += delegate
        {
            form.BringToFront();
            form.Activate();
            foreground.Start();
        };
        form.Disposed += delegate { foreground.Dispose(); };
    }

    private static void Style(Form form, Size size)
    {
        form.Icon = BrandIcon;
        form.ClientSize = size;
        form.Font = new Font("맑은 고딕", 10);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.BackColor = Color.FromArgb(245, 249, 249);
        form.ForeColor = Ink;
        form.FormBorderStyle = FormBorderStyle.FixedDialog;
        form.MaximizeBox = false;
    }

    private static Label Caption(string text, Rectangle bounds, bool heading = false)
    {
        var label = new Label { Text = text, Bounds = bounds, AutoEllipsis = true, ForeColor = heading ? Ink : Muted };
        if (heading) label.Font = new Font("맑은 고딕", 16, FontStyle.Bold);
        return label;
    }

    private static Button ActionButton(string text, Rectangle bounds, bool primary)
    {
        var button = new Button
        {
            Text = text, Bounds = bounds, FlatStyle = FlatStyle.Flat,
            BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Ink
        };
        button.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(197, 215, 218);
        return button;
    }

    private sealed class ArchiveEntry
    {
        public string Path = "";
        public string Size = "";
        public bool Directory;
        public bool Encrypted;
    }

    private static string ListArchive(string path, string? password, CancellationToken token)
    {
        return Run(ParentDirectory(path), ["l", "-slt", "-sccUTF-8", "-bsp0", "--", path],
            delegate { }, token, password);
    }

    private static List<ArchiveEntry> ParseArchiveEntries(string listing)
    {
        var entries = new List<ArchiveEntry>();
        using var reader = new StringReader(listing);
        string? line;
        while ((line = reader.ReadLine()) != null && line != "----------")
        {
        }

        ArchiveEntry? entry = null;
        while ((line = reader.ReadLine()) != null)
        {
            if (line.StartsWith("Path = ", StringComparison.Ordinal))
            {
                entry = new ArchiveEntry { Path = line[7..] };
                entries.Add(entry);
            }
            else if (line.Length == 0) entry = null;
            else if (entry != null)
            {
                if (line.StartsWith("Size = ", StringComparison.Ordinal)) entry.Size = line[7..];
                else if (line == "Folder = +" || line.StartsWith("Attributes = D", StringComparison.Ordinal))
                    entry.Directory = true;
                else if (line == "Encrypted = +") entry.Encrypted = true;
            }
        }

        return entries;
    }

    private static List<ArchiveEntry> ReadArchive(string path, string? password, CancellationToken token)
    {
        var entries = ParseArchiveEntries(ListArchive(path, password, token));
        if (!entries.Any(entry => entry.Encrypted)) return entries;
        if (password == null) throw new ArchivePasswordException();
        Run(ParentDirectory(path), ["t", "-sccUTF-8", "-bso0", "-bsp0", "--", path],
            delegate { }, token, password);
        return entries;
    }

    private static string ExtractPreview(string archive, string entry, string? password, CancellationToken token)
    {
        string session = Path.Combine(Path.GetTempPath(), "ZipKit", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        try
        {
            Run(ParentDirectory(archive), [
                "e", "-o" + session, "-sccUTF-8", "-bso0", "-bsp0",
                "-y", "-snl-", "-snh-", "-snz", "-spd", "-i!" + entry, "--", archive
            ], delegate { }, token, password);
            VerifyExtractedTree(session, token);
            string[] files = Directory.GetFileSystemEntries(session);
            string name = entry[(Math.Max(entry.LastIndexOf('/'), entry.LastIndexOf('\\')) + 1)..];
            if (files.Length != 1 || !File.Exists(files[0]) ||
                !string.Equals(Path.GetFileName(files[0]), name, StringComparison.OrdinalIgnoreCase))
                throw new IOException("선택한 파일을 압축에서 꺼낼 수 없습니다.");
            return files[0];
        }
        catch
        {
            Directory.Delete(session, true);
            throw;
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellFileInfo
    {
        public IntPtr Icon;
        public int IconIndex;
        public uint Attributes;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string DisplayName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string TypeName;
    }

    // LibraryImport cannot marshal the ByValTStr fields in ShellFileInfo.
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShellFileInfo info, uint size,
        uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(IntPtr icon);

    private sealed class ArchiveFolder
    {
        public readonly string Name;
        public readonly ArchiveFolder? Parent;
        public readonly string RelativePath;

        public readonly Dictionary<string, ArchiveFolder> Folders = new(StringComparer.Ordinal);

        public readonly List<ArchiveEntry> Files = [];

        private ArchiveFolder(string name, ArchiveFolder? parent)
        {
            Name = name;
            Parent = parent;
            RelativePath = parent?.Parent == null ? name : parent.RelativePath + "\\" + name;
        }

        public static ArchiveFolder Build(IEnumerable<ArchiveEntry> entries)
        {
            var root = new ArchiveFolder("", null);
            foreach (ArchiveEntry entry in entries)
            {
                string[] parts = entry.Path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) continue;
                int folderCount = entry.Directory ? parts.Length : parts.Length - 1;
                ArchiveFolder folder = root;
                for (int i = 0; i < folderCount; i++)
                {
                    if (!folder.Folders.TryGetValue(parts[i], out var child))
                    {
                        child = new ArchiveFolder(parts[i], folder);
                        folder.Folders.Add(parts[i], child);
                    }

                    folder = child;
                }

                if (!entry.Directory) folder.Files.Add(entry);
            }

            return root;
        }
    }

    private sealed class ArchiveWindow : Form
    {
        private readonly string archive;
        private readonly CancellationTokenSource cancel = new();
        private readonly Label location = Caption("", new Rectangle(24, 62, 652, 24));
        private ArchiveFolder? currentFolder;
        private readonly Label status = Caption("압축 파일 확인 중…", new Rectangle(24, 484, 470, 34));
        private readonly Button extract = ActionButton("압축 풀기", new Rectangle(562, 478, 114, 38), true);
        private readonly ImageList icons = new() { ColorDepth = ColorDepth.Depth32Bit };

        private readonly Dictionary<string, int> iconIndices = new(StringComparer.OrdinalIgnoreCase);

        private readonly ListView list = new()
        {
            Bounds = new Rectangle(24, 100, 652, 360), View = View.Details,
            FullRowSelect = true, MultiSelect = false, HideSelection = false,
            BorderStyle = BorderStyle.FixedSingle, Activation = ItemActivation.Standard
        };

        private string? password;

        public ArchiveWindow(string path)
        {
            archive = FirstRarVolume(Path.GetFullPath(path));
            Text = Path.GetFileName(archive) + " · 집킷";
            Style(this, new Size(700, 540));
            FormBorderStyle = FormBorderStyle.Sizable;
            MinimumSize = new Size(575, 365);
            MaximizeBox = true;
            StartPosition = FormStartPosition.CenterScreen;
            Controls.Add(Caption(Path.GetFileName(archive), new Rectangle(24, 20, 652, 34), true));
            location.Text = archive;
            location.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            Controls.Add(location);
            list.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            list.SmallImageList = icons;
            list.Columns.Add("이름");
            list.Columns.Add("크기").TextAlign = HorizontalAlignment.Right;
            list.ClientSizeChanged += delegate { ResizeArchiveColumns(); };
            list.MouseDoubleClick += async delegate(object? _, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                var row = list.GetItemAt(e.X, e.Y);
                if (row == null) return;
                if (row.Tag is ArchiveFolder folder) ShowFolder(folder);
                else await OpenEntry(row.Tag as ArchiveEntry);
            };
            list.KeyDown += async delegate(object? _, KeyEventArgs e)
            {
                var parent = currentFolder?.Parent;
                if (e.KeyCode == Keys.Back && parent != null)
                {
                    e.SuppressKeyPress = true;
                    ShowFolder(parent);
                }

                if (e.KeyCode != Keys.Enter || list.SelectedItems.Count != 1) return;
                e.SuppressKeyPress = true;
                var selected = list.SelectedItems[0].Tag;
                if (selected is ArchiveFolder folder) ShowFolder(folder);
                else await OpenEntry(selected as ArchiveEntry);
            };
            list.Enabled = false;
            status.Anchor = AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            extract.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            extract.Enabled = false;
            extract.Click += delegate
            {
                using var progress = new ProgressWindow("extract", archive, password);
                progress.ShowDialog(this);
            };
            Controls.AddRange(list, status, extract);
            ResizeArchiveColumns();
            Shown += async delegate { await LoadArchive(); };
            FormClosed += delegate { cancel.Cancel(); };
        }

        private static string GetEntryExtension(string path)
        {
            int dot = path.LastIndexOf('.');
            int separator = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\'));
            return dot > separator && dot < path.Length - 1 ? path[dot..] : "";
        }

        private int EntryIcon(ArchiveEntry entry)
        {
            string extension = entry.Directory ? "" : GetEntryExtension(entry.Path);
            string key = entry.Directory ? "<folder>" : extension;
            if (iconIndices.TryGetValue(key, out var index)) return index;

            const uint directory = 0x10, normal = 0x80;
            const uint smallIcon = 0x1, useFileAttributes = 0x10, icon = 0x100;
            var info = new ShellFileInfo();
            string sample = entry.Directory ? "Folder" : "File" + extension;
            var result = SHGetFileInfo(sample, entry.Directory ? directory : normal, ref info,
                (uint)Marshal.SizeOf<ShellFileInfo>(), icon | smallIcon | useFileAttributes);
            index = icons.Images.Count;
            if (result == IntPtr.Zero || info.Icon == IntPtr.Zero)
            {
                icons.Images.Add(SystemIcons.Application);
            }
            else
            {
                try
                {
                    icons.Images.Add(Icon.FromHandle(info.Icon));
                }
                finally
                {
                    if (!DestroyIcon(info.Icon)) Trace.TraceWarning("Windows에서 셸 아이콘을 해제하지 못했습니다.");
                }
            }

            iconIndices.Add(key, index);
            return index;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) icons.Dispose();
        }

        private static string EntryName(ArchiveEntry entry)
        {
            int separator = Math.Max(entry.Path.LastIndexOf('/'), entry.Path.LastIndexOf('\\'));
            return entry.Path[(separator + 1)..];
        }

        private void ShowFolder(ArchiveFolder folder)
        {
            currentFolder = folder;
            location.Text = folder.Parent == null ? archive : archive + "\\" + folder.RelativePath;
            int folderIcon = EntryIcon(new ArchiveEntry { Directory = true });
            var rows = new List<ListViewItem>();
            if (folder.Parent != null)
                rows.Add(new ListViewItem(["..", ""], folderIcon) { Tag = folder.Parent });

            rows.AddRange(folder.Folders.Values.OrderBy(child => child.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(child => new ListViewItem([child.Name, "폴더"], folderIcon) { Tag = child }));

            foreach (var entry in folder.Files.OrderBy(EntryName, StringComparer.CurrentCultureIgnoreCase))
            {
                string label = long.TryParse(entry.Size, out var size) ? size.ToString("N0") + " B" : "";
                rows.Add(new ListViewItem([EntryName(entry), label], EntryIcon(entry)) { Tag = entry });
            }

            list.BeginUpdate();
            try
            {
                list.Items.Clear();
                list.Items.AddRange([.. rows]);
            }
            finally
            {
                list.EndUpdate();
            }

            ResizeArchiveColumns();
            ShowItemCount();
        }

        private void ResizeArchiveColumns()
        {
            int width = list.ClientSize.Width - 2;
            if (width <= 0) return;

            int minimumSizeWidth = TextRenderer.MeasureText("999,999,999 B", list.Font).Width + 16;
            int sizeWidth = Math.Min(width / 2, Math.Max(minimumSizeWidth, width / 4));
            int nameWidth = width - sizeWidth;
            if (list.Columns[0].Width != nameWidth) list.Columns[0].Width = nameWidth;
            if (list.Columns[1].Width != sizeWidth) list.Columns[1].Width = sizeWidth;
        }

        private void ShowItemCount()
        {
            if (currentFolder == null) return;
            status.Text = (currentFolder.Folders.Count + currentFolder.Files.Count).ToString("N0") + "개 항목";
        }

        private async Task LoadArchive()
        {
            bool retry = false;
            while (!IsDisposed)
            {
                try
                {
                    var entries = await Task.Run(() => ReadArchive(archive, password, cancel.Token));
                    if (IsDisposed) return;
                    ShowFolder(ArchiveFolder.Build(entries));
                    list.Enabled = true;
                    extract.Enabled = true;
                    return;
                }
                catch (ArchivePasswordException)
                {
                    if (IsDisposed) return;
                    using (var dialog = new PasswordDialog(archive, retry))
                    {
                        if (await dialog.ShowDialogAsync(this) != DialogResult.OK)
                        {
                            Close();
                            return;
                        }

                        password = dialog.Password;
                    }

                    retry = true;
                    status.Text = "암호 확인 중…";
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    if (!IsDisposed) status.Text = ex.Message;
                    return;
                }
            }
        }

        private async Task OpenEntry(ArchiveEntry? entry)
        {
            if (!list.Enabled || entry == null) return;
            list.Enabled = false;
            extract.Enabled = false;
            status.Text = "선택한 파일을 여는 중…";
            try
            {
                string file = await Task.Run(() => ExtractPreview(archive, entry.Path, password, cancel.Token));
                if (IsDisposed) return;
                using (Process.Start(new ProcessStartInfo(file)
                       {
                           UseShellExecute = true, WorkingDirectory = ParentDirectory(file)
                       }))
                {
                }

                ShowItemCount();
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!IsDisposed) status.Text = ex.Message;
            }
            finally
            {
                if (!IsDisposed)
                {
                    list.Enabled = true;
                    extract.Enabled = true;
                }
            }
        }
    }

    private sealed class WorkBar : Control
    {
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility
            .Hidden)]
        public int Value
        {
            get;
            set
            {
                field = value;
                Invalidate();
            }
        }

        public WorkBar()
        {
            DoubleBuffered = true;
            AccessibleRole = AccessibleRole.ProgressBar;
            AccessibleName = "작업 진행률";
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            using var track = new SolidBrush(Color.FromArgb(221, 233, 234));
            using var fill = new SolidBrush(Accent);
            e.Graphics.FillRectangle(track, ClientRectangle);
            e.Graphics.FillRectangle(fill, 0, 0, Width * Value / 100, Height);
        }
    }

    private sealed class PasswordDialog : Form
    {
        private readonly TextBox passwordInput = new()
        {
            Bounds = new Rectangle(26, 108, 368, 30),
            UseSystemPasswordChar = true, MaxLength = 1024, AccessibleName = "압축 파일 암호"
        };

        public string Password => passwordInput.Text;

        public PasswordDialog(string path, bool retry)
        {
            Text = "집킷 · 압축 파일 암호";
            Style(this, new Size(420, 206));
            StartPosition = FormStartPosition.CenterParent;
            ShowInTaskbar = false;
            Controls.Add(Caption("압축 파일 암호", new Rectangle(26, 20, 368, 32), true));
            Controls.Add(Caption(Path.GetFileName(path), new Rectangle(26, 57, 368, 22)));
            Controls.Add(Caption(retry ? "암호가 맞지 않습니다. 다시 입력해 주세요." : "암호를 입력해 주세요.",
                new Rectangle(26, 82, 368, 23)));
            Controls.Add(passwordInput);
            var dismiss = ActionButton("취소", new Rectangle(207, 154, 89, 34), false);
            var submit = ActionButton("압축 풀기", new Rectangle(305, 154, 89, 34), true);
            dismiss.DialogResult = DialogResult.Cancel;
            submit.DialogResult = DialogResult.OK;
            submit.Enabled = false;
            passwordInput.TextChanged += delegate { submit.Enabled = passwordInput.TextLength > 0; };
            Controls.Add(dismiss);
            Controls.Add(submit);
            AcceptButton = submit;
            CancelButton = dismiss;
            ActiveControl = passwordInput;
        }
    }

    private sealed class ProgressWindow : Form
    {
        private readonly WorkBar bar = new() { Bounds = new Rectangle(28, 119, 464, 9) };
        private readonly Label status = Caption("준비 중…", new Rectangle(28, 142, 464, 25));
        private readonly Label result = Caption("", new Rectangle(28, 81, 464, 25));
        private readonly Button close = ActionButton("취소", new Rectangle(398, 183, 94, 35), false);
        private readonly CancellationTokenSource cancel = new();
        private readonly Stopwatch elapsed = new();
        private readonly ToolTip details = new();
        private bool finished;
        public int ExitCode { get; private set; }

        public ProgressWindow(string action, string path, string? verifiedPassword = null,
            CompressionOptions? compression = null)
        {
            ExitCode = 1;
            string title = action == "extract" ? "알아서 압축 풀기" : action.ToUpperInvariant() + "으로 압축하기";
            Text = "집킷 · " + title;
            Style(this, new Size(520, 240));
            if (action != "extract") OpenInFront(this);
            StartPosition = FormStartPosition.CenterScreen;
            Controls.Add(new PictureBox
            {
                Image = BrandIcon.ToBitmap(), SizeMode = PictureBoxSizeMode.Zoom,
                Bounds = new Rectangle(27, 24, 45, 45)
            });
            Controls.Add(Caption(title, new Rectangle(83, 29, 405, 36), true));
            Controls.AddRange(result, bar, status, close);
            SetResult(compression?.Sources?.Length > 1
                ? "선택한 항목 " + compression.Sources.Length + "개"
                : path);
            close.Click += delegate
            {
                if (finished) Close();
                else RequestCancel();
            };
            FormClosing += delegate(object? _, FormClosingEventArgs e)
            {
                if (finished) return;
                e.Cancel = true;
                RequestCancel();
            };
            Shown += async delegate { await Execute(action, path, verifiedPassword, compression); };
        }

        private async Task Execute(string action, string path, string? verifiedPassword, CompressionOptions? compression)
        {
            var preferences = UserPreferences.Load(UserPreferences.SettingsPath);
            var progress = new Progress<int>(UpdateProgress);
            CancellationToken token = cancel.Token;
            try
            {
                bool prompt = false;
                bool retry = false;
                string? password = verifiedPassword;
                if (action == "extract" && verifiedPassword == null)
                {
                    status.Text = "압축 파일 확인 중…";
                    prompt = await Task.Run(() => NeedsPassword(path, token), token);
                }

                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    if (prompt)
                    {
                        status.Text = "암호 입력 대기 중…";
                        using var dialog = new PasswordDialog(path, retry);
                        if (await dialog.ShowDialogAsync(this) != DialogResult.OK) throw new OperationCanceledException();
                        password = dialog.Password;
                    }

                    status.Text = "작업 준비 중…";
                    bar.Value = 0;
                    elapsed.Restart();
                    try
                    {
                        ArchiveOriginal[]? originals = null;
                        bool recycle = action == "extract" && preferences.RecycleOnExtract;
                        string output = await Task.Run(() =>
                        {
                            if (recycle)
                            {
                                try
                                {
                                    originals = PlanOriginalRemoval(path, password, token);
                                }
                                catch (IOException)
                                {
                                }
                                catch (UnauthorizedAccessException)
                                {
                                }
                            }

                            var report = ((IProgress<int>)progress).Report;
                            return compression == null
                                ? Work(action, path, report, token, password)
                                : CreateArchive(path, compression, report, token);
                        }, token);
                        string warning = recycle && !token.IsCancellationRequested ? RecycleOriginals(originals) : "";
                        if (action == "extract" && preferences.OpenResultFolder && !token.IsCancellationRequested)
                        {
                            try
                            {
                                string folder = Directory.Exists(output) ? output : ParentDirectory(output);
                                using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true }))
                                {
                                }
                            }
                            catch (Exception ex)
                            {
                                warning += "\n결과 폴더를 열지 못했습니다. " + ex.Message;
                            }
                        }

                        bar.Value = 100;
                        status.Text = warning.Length == 0 ? "완료 · 100%" : "압축 해제 완료 · 추가 작업 확인";
                        SetResult(warning.Length == 0 ? output : output + "\n" + warning.Trim());
                        ExitCode = 0;
                        break;
                    }
                    catch (ArchivePasswordException)
                    {
                        if (action != "extract") throw;
                        prompt = true;
                        retry = password != null;
                        password = null;
                        bar.Value = 0;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                status.Text = "작업을 취소했습니다.";
                bar.Value = 0;
            }
            catch (Exception ex)
            {
                status.Text = "작업을 완료하지 못했습니다.";
                bar.Value = 0;
                SetResult(ex.Message);
            }
            finally
            {
                finished = true;
                close.Text = "닫기";
                close.Enabled = true;
            }
        }

        private void SetResult(string text)
        {
            result.Text = text;
            details.SetToolTip(result, text);
        }

        private void RequestCancel()
        {
            close.Enabled = false;
            status.Text = "취소 중…";
            cancel.Cancel();
        }

        private void UpdateProgress(int value)
        {
            if (finished || cancel.IsCancellationRequested) return;
            switch (value)
            {
                case ScanningArchive:
                    elapsed.Reset();
                    status.Text = "Windows Defender · 압축 파일 검사 중…";
                    return;
                case ScanningExtractedFiles:
                    status.Text = "Windows Defender · 압축을 푼 파일 검사 중…";
                    return;
            }

            if (!elapsed.IsRunning) elapsed.Start();
            bar.Value = Math.Min(99, Math.Max(bar.Value, value));
            double seconds = value > 0 ? elapsed.Elapsed.TotalSeconds * (100.0 - value) / value : 0;
            status.Text = value >= 100
                ? "마무리 중…"
                : bar.Value + "% · 예상 남은 시간 " +
                  (value <= 0 ? "계산 중…" : TimeSpan.FromSeconds(Math.Max(0, seconds)).ToString(@"hh\:mm\:ss"));
        }
    }

    [GeneratedRegex(@"^\d+\.\d+\.\d+\.\d+$")]
    private static partial Regex DefenderPlatformVersion { get; }

    [GeneratedRegex("(\\\\*)(\"|$)")]
    private static partial Regex MyRegex { get; }

    [GeneratedRegex(@"^(\d{1,3})%(?:\s|$)")]
    private static partial Regex MyRegex3 { get; }

    [GeneratedRegex(@"^(.+)\.(?:zip|7z)\.001$", RegexOptions.IgnoreCase, "ko-KR")]
    private static partial Regex MyRegex4 { get; }

    [GeneratedRegex(@"(?m)^Encrypted = \+\r?$")]
    private static partial Regex MyRegex5 { get; }

    [GeneratedRegex(@"(?m)^Volumes = ([0-9]+)\r?$")]
    private static partial Regex MyRegex7 { get; }

    [GeneratedRegex(@"(?im)^(?:ERROR:\s*)?(?:Wrong password\s*:|Data Error in encrypted file\. Wrong password\?|Cannot open encrypted archive\. Wrong password\?)", RegexOptions.None, "ko-KR")]
    private static partial Regex MyRegex1 { get; }

    [GeneratedRegex(@"(?m)^Enter password \(will not be echoed\):\s*$")]
    private static partial Regex MyRegex2 { get; }

    [GeneratedRegex(@"(?m)^Total Physical Size = ([0-9]+)\r?$")]
    private static partial Regex MyRegex8 { get; }

    [GeneratedRegex(@"(?m)^Multivolume = \+\r?$")]
    private static partial Regex MyRegex9 { get; }

    [GeneratedRegex(@"^\.z[0-9]+$", RegexOptions.IgnoreCase, "ko-KR")]
    private static partial Regex MyRegex11 { get; }

    [GeneratedRegex(@"^\.0+1$")]
    private static partial Regex MyRegex10 { get; }
}

[ComVisible(true), Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ZipKitClassFactory
{
    [PreserveSig]
    int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr result);

    [PreserveSig]
    int LockServer([MarshalAs(UnmanagedType.Bool)] bool locked);
}

[StructLayout(LayoutKind.Sequential)]
public struct ZipKitDropPoint
{
    public int X;
    public int Y;
}

[ComVisible(true), Guid("00000122-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface ZipKitDropTarget
{
    [PreserveSig]
    int DragEnter(System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, ZipKitDropPoint point,
        ref uint effect);

    [PreserveSig]
    int DragOver(uint keys, ZipKitDropPoint point, ref uint effect);

    [PreserveSig]
    int DragLeave();

    [PreserveSig]
    int Drop(System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, ZipKitDropPoint point,
        ref uint effect);
}

internal static partial class ExplorerSelection
{
    [LibraryImport("ole32.dll")]
    private static partial int CoRegisterClassObject(ref Guid id, IntPtr factory, uint context, uint flags,
        out uint cookie);

    [LibraryImport("ole32.dll")]
    private static partial int CoRevokeClassObject(uint cookie);

    // STGMEDIUM requires runtime COM interface marshalling.
    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref System.Runtime.InteropServices.ComTypes.STGMEDIUM medium);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(IntPtr drop, uint index, StringBuilder? path, uint capacity);

    public static string[]? Receive(Guid id)
    {
        Application.OleRequired();
        using var context = new ApplicationContext();
        using var dispatcher = new Control();
        using var timeout = new System.Windows.Forms.Timer();
        return Receive(id, context, dispatcher, timeout);
    }

    private static string[]? Receive(Guid id, ApplicationContext context, Control dispatcher,
        System.Windows.Forms.Timer timeout)
    {
        string[]? received = null;
        timeout.Interval = 30000;
        // Create the handle on the message-loop thread before COM can dispatch a callback.
        _ = dispatcher.Handle;
        timeout.Tick += delegate { context.ExitThread(); };
        var target = new SelectionTarget(paths => dispatcher.BeginInvoke(delegate
        {
            received = paths;
            context.ExitThread();
        }));
        var factory = new Factory(target);
        IntPtr pointer = Marshal.GetComInterfaceForObject(factory, typeof(ZipKitClassFactory));
        uint cookie;
        try
        {
            Marshal.ThrowExceptionForHR(CoRegisterClassObject(ref id, pointer, 4, 0, out cookie));
        }
        finally
        {
            Marshal.Release(pointer);
        }

        try
        {
            timeout.Start();
            Application.Run(context);
        }
        finally
        {
            int result = CoRevokeClassObject(cookie);
            if (result < 0)
                Trace.TraceWarning("COM 클래스 등록을 해제하지 못했습니다. HRESULT: 0x{0:X8}", result);
            GC.KeepAlive(factory);
        }

        return received;
    }

    private static string[] ReadPaths(System.Runtime.InteropServices.ComTypes.IDataObject data)
    {
        var format = new System.Runtime.InteropServices.ComTypes.FORMATETC
        {
            cfFormat = 15, // CF_HDROP
            dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
            lindex = -1,
            tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL
        };
        data.GetData(ref format, out var medium);
        try
        {
            uint count = DragQueryFile(medium.unionmember, uint.MaxValue, null, 0);
            var paths = new string[count];
            for (uint index = 0; index < count; index++)
            {
                uint length = DragQueryFile(medium.unionmember, index, null, 0);
                var buffer = new StringBuilder((int)length + 1);
                if (DragQueryFile(medium.unionmember, index, buffer, (uint)buffer.Capacity) != length || length == 0)
                    throw new IOException("선택한 파일 경로를 읽지 못했습니다.");
                paths[index] = buffer.ToString();
            }

            return paths;
        }
        finally
        {
            ReleaseStgMedium(ref medium);
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Factory(SelectionTarget target) : ZipKitClassFactory
    {
        public int CreateInstance(IntPtr outer, ref Guid iid, out IntPtr result)
        {
            result = IntPtr.Zero;
            if (outer != IntPtr.Zero) return unchecked((int)0x80040110);
            IntPtr unknown = Marshal.GetIUnknownForObject(target);
            try
            {
                return Marshal.QueryInterface(unknown, in iid, out result);
            }
            finally
            {
                Marshal.Release(unknown);
            }
        }

        public int LockServer(bool locked)
        {
            return 0;
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class SelectionTarget(Action<string[]> accept) : ZipKitDropTarget
    {
        public int DragEnter(System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, ZipKitDropPoint point,
            ref uint effect)
        {
            effect = 1; // Copy, never move the selected files.
            return 0;
        }

        public int DragOver(uint keys, ZipKitDropPoint point, ref uint effect)
        {
            effect = 1;
            return 0;
        }

        public int DragLeave()
        {
            return 0;
        }

        public int Drop(System.Runtime.InteropServices.ComTypes.IDataObject data, uint keys, ZipKitDropPoint point,
            ref uint effect)
        {
            try
            {
                string[] paths = ReadPaths(data);
                if (paths.Length == 0)
                {
                    effect = 0;
                    return 0;
                }

                accept(paths);
                effect = 1;
                return 0;
            }
            catch (Exception ex)
            {
                effect = 0;
                return Marshal.GetHRForException(ex);
            }
        }
    }
}
