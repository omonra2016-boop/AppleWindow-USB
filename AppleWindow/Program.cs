using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AppleWindow;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm());
    }
}

internal sealed class MainForm : Form
{
    private readonly Button scanButton = new() { Text = "Найти iPhone", AutoSize = true };
    private readonly Button chooseButton = new() { Text = "Папка на компьютере…", AutoSize = true };
    private readonly Button copyButton = new() { Text = "Скопировать фото и видео", AutoSize = true, Enabled = false };
    private readonly Label status = new() { AutoSize = true, Text = "Подключите iPhone кабелем и разблокируйте его." };
    private readonly Label destinationLabel = new() { AutoSize = true, Text = "Папка назначения: не выбрана" };
    private readonly ProgressBar progress = new() { Width = 520, Height = 18 };
    private string? destination;
    private List<PhoneFolder> dcimFolders = new();

    public MainForm()
    {
        Text = "AppleWindow 0.1.3";
        Width = 760;
        Height = 290;
        MinimumSize = new Size(640, 250);
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);

        var layout = new FlowLayoutPanel {
            Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown,
            Padding = new Padding(22), WrapContents = false, AutoScroll = true
        };
        var title = new Label {
            Text = "AppleWindow 0.1.3  |  перенос фото и видео с iPhone",
            AutoSize = true, Font = new Font("Segoe UI Semibold", 15),
            Margin = new Padding(0, 0, 0, 18)
        };
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = true };
        buttons.Controls.Add(scanButton);
        buttons.Controls.Add(chooseButton);
        buttons.Controls.Add(copyButton);
        layout.Controls.Add(title);
        layout.Controls.Add(buttons);
        layout.Controls.Add(status);
        layout.Controls.Add(destinationLabel);
        layout.Controls.Add(progress);
        Controls.Add(layout);

        scanButton.Click += async (_, _) => await ScanAsync();
        chooseButton.Click += (_, _) => ChooseDestination();
        copyButton.Click += async (_, _) => await CopyAsync();
    }

    private void ChooseDestination()
    {
        using var dialog = new FolderBrowserDialog {
            Description = "Выберите папку, куда сохранить фото и видео",
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true
        };
        if (dialog.ShowDialog(this) == DialogResult.OK) {
            destination = dialog.SelectedPath;
            destinationLabel.Text = $"Папка назначения: {destination}";
            UpdateCopyButton();
        }
    }

    private async Task ScanAsync()
    {
        scanButton.Enabled = false;
        copyButton.Enabled = false;
        status.Text = "Ищу iPhone и доступные фото…";
        dcimFolders.Clear();
        try {
            dcimFolders = await ShellPhoneAccess.RunStaAsync(ShellPhoneAccess.FindDcimFolders);
            status.Text = dcimFolders.Count > 0
                ? $"Найдено хранилище iPhone. Источников: {dcimFolders.Count}. Можно копировать."
                : "iPhone не найден или DCIM недоступна. " + ShellPhoneAccess.LastScanDiagnostics;
        }
        catch (Exception ex) {
            status.Text = "Не удалось обратиться к iPhone: " + ex.Message;
        }
        finally {
            scanButton.Enabled = true;
            UpdateCopyButton();
        }
    }

    private void UpdateCopyButton() =>
        copyButton.Enabled = dcimFolders.Count > 0 && !string.IsNullOrWhiteSpace(destination);

    private async Task CopyAsync()
    {
        if (destination is null || dcimFolders.Count == 0) return;
        scanButton.Enabled = chooseButton.Enabled = copyButton.Enabled = false;
        progress.Value = 0;
        status.Text = "Копирование началось. Не отключайте iPhone.";
        var reporter = new Progress<CopyProgress>(p => {
            status.Text = p.Message;
            progress.Style = p.Indeterminate ? ProgressBarStyle.Marquee : ProgressBarStyle.Blocks;
            if (!p.Indeterminate) progress.Value = Math.Clamp(p.Percent, 0, 100);
        });
        try {
            var result = await ShellPhoneAccess.RunStaAsync(() => ShellPhoneAccess.CopyDcim(dcimFolders, destination, reporter));
            progress.Style = ProgressBarStyle.Blocks;
            progress.Value = 100;
            status.Text = $"Готово. Скопировано: {result.Copied}, пропущено: {result.Skipped}." +
                (result.Errors.Count > 0 ? " Первая ошибка: " + result.Errors[0] : "");
        }
        catch (Exception ex) {
            progress.Style = ProgressBarStyle.Blocks;
            status.Text = "Ошибка копирования: " + ex.Message;
        }
        finally {
            scanButton.Enabled = chooseButton.Enabled = true;
            UpdateCopyButton();
        }
    }
}

internal sealed record PhoneFolder(object ShellFolder, string Name);
internal sealed record CopyProgress(string Message, int Percent, bool Indeterminate = false);
internal sealed record CopyResult(int Copied, int Skipped, IReadOnlyList<string> Errors);

internal static class ShellPhoneAccess
{
    private static readonly BlockingCollection<Action> Queue = new();
    private static readonly Thread Worker = StartWorker();

    private static Thread StartWorker()
    {
        var thread = new Thread(() =>
        {
            foreach (var work in Queue.GetConsumingEnumerable()) work();
        });
        thread.IsBackground = true;
        thread.Name = "AppleWindow Shell STA";
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return thread;
    }

    public static Task<T> RunStaAsync<T>(Func<T> action)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue.Add(() =>
        {
            try { completion.SetResult(action()); }
            catch (Exception ex) { completion.SetException(ex); }
        });
        return completion.Task;
    }

    private const int ThisPc = 17;

    public static string LastScanDiagnostics { get; private set; } = "";
    private static object? _shellApplication;

    // Shell.Application и все его COM-объекты живут на одном постоянном STA-потоке.
    // Не освобождаем оболочку между поиском устройства и копированием.
    private static dynamic GetShellApplication()
    {
        if (_shellApplication is null)
        {
            var shellType = Type.GetTypeFromProgID("Shell.Application")
                ?? throw new InvalidOperationException("Компонент Windows Shell недоступен.");
            _shellApplication = Activator.CreateInstance(shellType)
                ?? throw new InvalidOperationException("Не удалось запустить Windows Shell.");
        }
        return _shellApplication;
    }

    public static List<PhoneFolder> FindDcimFolders()
    {
        var found = new List<PhoneFolder>();
        var storageFallback = new List<PhoneFolder>();
        var seen = new List<string>();
        var candidates = new List<string>();
        var errors = new List<string>();
        var listing = new List<string>();
        int foldersVisited = 0;
        int entriesSeen = 0;
        dynamic shell = GetShellApplication();
        try {
            dynamic root = shell.NameSpace(ThisPc);
            if (root is null) {
                LastScanDiagnostics = "Windows Shell не открыл раздел «Этот компьютер».";
                return found;
            }

            foreach (var device in Enumerate(root.Items())) {
                string name = SafeName(device);
                seen.Add(string.IsNullOrWhiteSpace(name) ? "(без имени)" : name);
                if (!SafeIsFolder(device)) continue;
                if (!name.Contains("iPhone", StringComparison.OrdinalIgnoreCase) &&
                    !name.Contains("Apple", StringComparison.OrdinalIgnoreCase)) continue;

                candidates.Add(name);
                try {
                    dynamic deviceFolder = device.GetFolder;
                    FindDcimRecursive(deviceFolder, name, 0, found, storageFallback, errors, listing, ref foldersVisited, ref entriesSeen);
                } catch (Exception ex) {
                    errors.Add(FormatError(name, ex));
                }
            }

            if (found.Count == 0 && storageFallback.Count > 0) found.AddRange(storageFallback);

            LastScanDiagnostics = found.Count > 0
                ? (storageFallback.Count > 0 && found.Count == storageFallback.Count
                    ? "DCIM не обнаружена. Используем доступное хранилище Internal Storage: "
                    : "Найдены папки DCIM: ") + found.Count
                : candidates.Count > 0
                    ? "Устройство обнаружено (" + string.Join(", ", candidates) + "), но DCIM не найдена. " +
                      $"Проверено папок: {foldersVisited}, элементов: {entriesSeen}. " +
                      (errors.Count == 0 ? "Ошибок чтения Windows не вернула." : string.Join(" | ", errors.Take(5))) +
                      " Содержимое: " + (listing.Count == 0 ? "(пусто)" : string.Join("; ", listing.Take(30)))
                    : "Windows Shell видит в «Этот компьютер»: " +
                      (seen.Count == 0 ? "ни одного устройства." : string.Join(", ", seen.Take(12))) +
                      (seen.Count > 12 ? "…" : "") +
                      ". Если iPhone здесь нет, проверим службу Apple Mobile Device и USB-подключение.";
            return found;
        }
        finally { GC.KeepAlive(shell); }
    }

    private static void FindDcimRecursive(dynamic folder, string path, int depth, List<PhoneFolder> found,
        List<PhoneFolder> storageFallback, List<string> errors, List<string> listing, ref int foldersVisited, ref int entriesSeen)
    {
        if (depth > 8) return;
        foldersVisited++;
        dynamic items;
        int count;
        try {
            items = folder.Items();
            count = (int)items.Count;
        } catch (Exception ex) {
            errors.Add(FormatError(path + " (чтение списка)", ex));
            return;
        }

        for (int i = 0; i < count; i++) {
            dynamic item;
            try {
                item = items.Item(i);
                entriesSeen++;
            } catch (Exception ex) {
                errors.Add(FormatError(path + " (элемент " + i + ")", ex));
                continue;
            }

            string name = SafeName(item);
            bool isFolder = SafeIsFolder(item);
            listing.Add(path + " → " + (string.IsNullOrWhiteSpace(name) ? "(без имени)" : name) + (isFolder ? " [папка]" : " [файл]"));
            if (!isFolder) continue;
            if (name.Equals("Internal Storage", StringComparison.OrdinalIgnoreCase)) {
                try { storageFallback.Add(new PhoneFolder(item.GetFolder, path + "\\\\" + name)); }
                catch (Exception ex) { errors.Add(FormatError(path + "\\\\" + name, ex)); }
            }
            if (name.Equals("DCIM", StringComparison.OrdinalIgnoreCase)) {
                try { found.Add(new PhoneFolder(item.GetFolder, path + "\\\\" + name)); }
                catch (Exception ex) { errors.Add(FormatError(path + "\\\\" + name, ex)); }
                continue;
            }

            try {
                dynamic child = item.GetFolder;
                FindDcimRecursive(child, path + "\\\\" + name, depth + 1, found,
                    storageFallback, errors, listing, ref foldersVisited, ref entriesSeen);
            } catch (Exception ex) {
                errors.Add(FormatError(path + "\\\\" + name, ex));
            }
        }
    }

    private static string FormatError(string stage, Exception ex)
    {
        Exception actual = ex is System.Reflection.TargetInvocationException tie && tie.InnerException is not null
            ? tie.InnerException : ex;
        string hresult = "0x" + actual.HResult.ToString("X8");
        return stage + ": " + actual.Message + " [" + hresult + "]";
    }

    public static CopyResult CopyDcim(List<PhoneFolder> sources, string destination, IProgress<CopyProgress> progress)
    {
        dynamic shell = GetShellApplication();
        int copied = 0, skipped = 0;
        var errors = new List<string>();
        try {
            foreach (var source in sources) {
                string folderName = source.Name.Contains("Internal Storage", StringComparison.OrdinalIgnoreCase) ? "iPhone" : "DCIM";
                string targetRoot = Path.Combine(destination, folderName);
                Directory.CreateDirectory(targetRoot);
                dynamic targetFolder = shell.NameSpace(targetRoot);
                if (targetFolder is null) throw new IOException("Не удалось открыть папку назначения.");
                CopyFolder(shell, source.ShellFolder, targetFolder, targetRoot, ref copied, ref skipped, errors, progress);
            }
            return new CopyResult(copied, skipped, errors);
        }
        finally { GC.KeepAlive(shell); }
    }

    private static void CopyFolder(dynamic shell, dynamic sourceFolder, dynamic targetFolder, string targetPath,
        ref int copied, ref int skipped, List<string> errors, IProgress<CopyProgress> progress)
    {
        foreach (var item in Enumerate(sourceFolder.Items())) {
            string name = Sanitize(SafeName(item));
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (SafeIsFolder(item)) {
                string childPath = Path.Combine(targetPath, name);
                Directory.CreateDirectory(childPath);
                dynamic? childTarget = shell.NameSpace(childPath);
                if (childTarget is null) { skipped++; continue; }
                try {
                    dynamic childSource = item.GetFolder;
                    CopyFolder(shell, childSource, childTarget, childPath, ref copied, ref skipped, errors, progress);
                } catch (Exception ex) {
                    skipped++;
                    errors.Add(FormatError(childPath, ex));
                }
                finally { Release(childTarget); }
                continue;
            }

            string filePath = Path.Combine(targetPath, name);
            if (File.Exists(filePath)) { skipped++; continue; }

            try {
                long expected = SafeSize(item);
                progress.Report(new CopyProgress($"Копирую: {name}", 0, true));
                targetFolder.CopyHere(item, 20);
                long timeoutSeconds = expected > 0
                    ? Math.Clamp(60L + expected / (1024L * 1024L), 60L, 900L)
                    : 180L;
                if (WaitForCopy(filePath, expected, TimeSpan.FromSeconds(timeoutSeconds))) {
                    copied++;
                    progress.Report(new CopyProgress($"Скопировано: {copied}. Последний файл: {name}", 0, true));
                } else {
                    skipped++;
                    errors.Add($"Тайм-аут ожидания файла: {name} (ожидание {timeoutSeconds} сек.)");
                    progress.Report(new CopyProgress($"Не дождался завершения: {name}", 0, true));
                }
            } catch (Exception ex) {
                skipped++;
                errors.Add(FormatError(name, ex));
                progress.Report(new CopyProgress($"Ошибка файла: {name}", 0, true));
            }
        }
    }

    private static bool WaitForCopy(string path, long expected, TimeSpan timeout)
    {
        var timer = Stopwatch.StartNew();
        long lastLength = -1;
        int stable = 0;
        while (timer.Elapsed < timeout) {
            try {
                if (File.Exists(path)) {
                    long length = new FileInfo(path).Length;
                    if (length == lastLength && (expected <= 0 || length >= expected)) stable++;
                    else stable = 0;
                    lastLength = length;
                    if (stable >= 3) return true;
                }
            } catch { }
            Thread.Sleep(700);
        }
        return false;
    }

    private static IEnumerable<dynamic> Enumerate(dynamic items)
    {
        int count = 0;
        try { count = (int)items.Count; } catch { }
        for (int i = 0; i < count; i++) {
            dynamic? item = null;
            try { item = items.Item(i); } catch { }
            if (item is not null) yield return item;
        }
    }

    private static string SafeName(dynamic item)
    {
        try { return Convert.ToString(item.Name) ?? ""; } catch { return ""; }
    }

    private static bool SafeIsFolder(dynamic item)
    {
        try { return (bool)item.IsFolder; } catch { return false; }
    }

    private static long SafeSize(dynamic item)
    {
        try { return Convert.ToInt64(item.Size); } catch { return -1; }
    }

    private static string Sanitize(string value)
    {
        foreach (char c in Path.GetInvalidFileNameChars()) value = value.Replace(c, '_');
        return value.Trim();
    }

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value)) {
            try { Marshal.FinalReleaseComObject(value); } catch { }
        }
    }
}
