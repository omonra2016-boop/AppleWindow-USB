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
        Text = "AppleWindow 0.1.5";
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
            Text = "AppleWindow 0.1.5  |  перенос фото и видео с iPhone",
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

    private sealed record PendingCopy(string Name, string TempDirectory, string TempPath, string FinalPath, long Expected, object SourceItem, object TargetFolder);

    public static CopyResult CopyDcim(List<PhoneFolder> sources, string destination, IProgress<CopyProgress> progress)
    {
        dynamic shell = GetShellApplication();
        int copied = 0, skipped = 0;
        var errors = new List<string>();
        var pending = new List<PendingCopy>();
        var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string stagingRoot = Path.Combine(destination, ".AppleWindow-Transfer");
        Directory.CreateDirectory(stagingRoot);
        try {
            try { new DirectoryInfo(stagingRoot).Attributes |= FileAttributes.Hidden; } catch { }

            foreach (var source in sources) {
                try {
                    QueueFolder(shell, source.ShellFolder, destination, stagingRoot,
                        pending, reservedPaths, ref skipped, errors);
                } catch (Exception ex) {
                    errors.Add(FormatError(source.Name, ex));
                }
            }

            int total = pending.Count;
            progress.Report(new CopyProgress(
                total == 0 ? "Новых файлов для копирования нет." : $"Передача поставлена в очередь: {total} файлов…",
                0, total > 0));

            var states = pending.ToDictionary(x => x.TempPath, _ => (LastLength: -1L, Stable: 0),
                StringComparer.OrdinalIgnoreCase);
            var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            DateTime deadline = DateTime.UtcNow.AddMinutes(45);

            while (completed.Count < pending.Count && DateTime.UtcNow < deadline) {
                // Shell.CopyHere выполняется асинхронно и может отправлять COM/оконные
                // сообщения в STA-поток. Без обработки очереди сообщений копирование
                // с виртуального устройства iPhone может зависнуть до появления файла.
                System.Windows.Forms.Application.DoEvents();

                foreach (var file in pending) {
                    if (completed.Contains(file.TempPath)) continue;
                    try {
                        if (!File.Exists(file.TempPath)) continue;
                        long length = new FileInfo(file.TempPath).Length;
                        var state = states[file.TempPath];

                        if (file.Expected > 0 && length > file.Expected) {
                            errors.Add($"Размер файла больше ожидаемого: {file.Name} ({length} вместо {file.Expected} байт).");
                            completed.Add(file.TempPath);
                            Release(file.TargetFolder);
                            continue;
                        }

                        int stable = file.Expected > 0
                            ? (length == file.Expected ? state.Stable + 1 : 0)
                            : (length == state.LastLength ? state.Stable + 1 : 0);
                        states[file.TempPath] = (length, stable);

                        // Два последовательных подтверждения размера вместо прежних
                        // трёх проверок с ожиданием по 700 мс для каждого файла.
                        if (stable < 2) continue;

                        string finalPath = file.FinalPath;
                        if (File.Exists(finalPath))
                            finalPath = GetUniquePath(destination, file.Name, reservedPaths);
                        File.Move(file.TempPath, finalPath);
                        copied++;
                        completed.Add(file.TempPath);
                        Release(file.TargetFolder);
                        progress.Report(new CopyProgress(
                            $"Скопировано {copied} из {total}: {file.Name}",
                            total == 0 ? 100 : copied * 100 / total));
                        try { Directory.Delete(file.TempDirectory, true); } catch { }
                    } catch (Exception ex) {
                        errors.Add(FormatError(file.Name, ex));
                        completed.Add(file.TempPath);
                        Release(file.TargetFolder);
                    }
                }

                if (completed.Count < pending.Count) Thread.Sleep(100);
            }

            foreach (var file in pending) {
                if (completed.Contains(file.TempPath)) continue;
                skipped++;
                errors.Add($"Не удалось подтвердить завершение копирования: {file.Name}. Временный файл оставлен для проверки.");
                Release(file.TargetFolder);
            }

            if (completed.Count == pending.Count) {
                try { Directory.Delete(stagingRoot, true); } catch { }
            }

            progress.Report(new CopyProgress(
                $"Передача завершена. Скопировано: {copied}, пропущено: {skipped}.",
                100));
            return new CopyResult(copied, skipped, errors);
        }
        finally { GC.KeepAlive(shell); }
    }

    private static void QueueFolder(dynamic shell, dynamic sourceFolder, string destination,
        string stagingRoot, List<PendingCopy> pending, HashSet<string> reservedPaths,
        ref int skipped, List<string> errors)
    {
        foreach (var item in Enumerate(sourceFolder.Items())) {
            string name = Sanitize(SafeName(item));
            if (string.IsNullOrWhiteSpace(name)) continue;

            if (SafeIsFolder(item)) {
                try {
                    dynamic childSource = item.GetFolder;
                    QueueFolder(shell, childSource, destination, stagingRoot,
                        pending, reservedPaths, ref skipped, errors);
                } catch (Exception ex) {
                    skipped++;
                    errors.Add(FormatError(name, ex));
                }
                continue;
            }

            try {
                long expected = SafeSize(item);
                string candidate = Path.Combine(destination, name);

                // Уже полностью скопированный файл считаем готовым.
                if (File.Exists(candidate) && expected > 0) {
                    try {
                        if (new FileInfo(candidate).Length == expected) {
                            skipped++;
                            reservedPaths.Add(candidate);
                            continue;
                        }
                    } catch { }
                }

                // Ничего не перезаписываем. При конфликте выбираем имя с номером.
                if (File.Exists(candidate) || reservedPaths.Contains(candidate))
                    candidate = GetUniquePath(destination, name, reservedPaths);
                reservedPaths.Add(candidate);

                string tempDirectory = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDirectory);
                dynamic targetFolder = shell.NameSpace(tempDirectory);
                if (targetFolder is null)
                    throw new IOException("Windows Shell не открыл временную папку для передачи.");

                try {
                    targetFolder.CopyHere(item, 20);
                    pending.Add(new PendingCopy(name, tempDirectory,
                        Path.Combine(tempDirectory, name), candidate, expected, item, targetFolder));
                } catch {
                    Release(targetFolder);
                    throw;
                }
            } catch (Exception ex) {
                skipped++;
                errors.Add(FormatError(name, ex));
            }
        }
    }

    private static string GetUniquePath(string destination, string name, HashSet<string> reservedPaths)
    {
        string stem = Path.GetFileNameWithoutExtension(name);
        string extension = Path.GetExtension(name);
        for (int number = 2; number < 100000; number++) {
            string candidate = Path.Combine(destination, $"{stem} ({number}){extension}");
            if (!File.Exists(candidate) && !reservedPaths.Contains(candidate))
                return candidate;
        }
        throw new IOException("Не удалось подобрать свободное имя для файла: " + name);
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
