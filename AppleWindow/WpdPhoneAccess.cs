using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PortableDeviceApiLib;
using ComIStream = System.Runtime.InteropServices.ComTypes.IStream;

namespace AppleWindow;

// Native Windows Portable Devices (WPD) backend.
// All COM objects are created and used on one STA worker thread.
internal static class WpdPhoneAccess
{
    private static readonly BlockingCollection<Action> Queue = new();
    private static readonly Thread Worker = StartWorker();
    private static PortableDeviceClass? _device;
    private static IPortableDeviceContent? _content;
    private static IPortableDeviceProperties? _properties;
    private static string _deviceName = "";
    public static string LastScanDiagnostics { get; private set; } = "";

    private const string DeviceRoot = "DEVICE";
    private static readonly Guid FolderContentType =
        new(0x27E2E392, 0xA111, 0x48E0, 0xAB, 0x0C, 0xE1, 0x77, 0x05, 0xA0, 0x5F, 0x85);
    private static readonly Guid FunctionalContentType =
        new(0x99ED0160, 0x17FF, 0x4C44, 0x9D, 0x98, 0x1D, 0x7A, 0x6F, 0x94, 0x19, 0x21);

    private static _tagpropertykey Key(uint pid) => new()
    {
        fmtid = new Guid(0xEF6B490D, 0x5CD8, 0x437A, 0xAF, 0xFC, 0xDA, 0x8B, 0x60, 0xEE, 0x4A, 0x3C),
        pid = pid
    };

    private static readonly _tagpropertykey ObjectNameKey = Key(4);
    private static readonly _tagpropertykey ObjectOriginalFileNameKey = Key(12);
    private static readonly _tagpropertykey ObjectContentTypeKey = Key(7);
    private static readonly _tagpropertykey ObjectSizeKey = Key(11);
    private static readonly _tagpropertykey ResourceDefaultKey = new()
    {
        fmtid = new Guid(0xE81E79BE, 0x34F0, 0x41BF, 0xB5, 0x3F, 0xF1, 0xA0, 0x6A, 0xE8, 0x78, 0x42),
        pid = 0
    };
    private static readonly _tagpropertykey DeviceFriendlyNameKey = new()
    {
        fmtid = new Guid(0x26D4979A, 0xE643, 0x4626, 0x9E, 0x2B, 0x73, 0x6D, 0xC0, 0xC9, 0x2F, 0xDC),
        pid = 12
    };

    private sealed record WpdObject(string Id, string Name, bool IsFolder, long Size);
    private sealed record PendingWpdFile(string Id, string Name, string TargetDirectory, string FinalPath, long ExpectedSize);

    private static Thread StartWorker()
    {
        var thread = new Thread(() =>
        {
            foreach (var work in Queue.GetConsumingEnumerable()) work();
        });
        thread.IsBackground = true;
        thread.Name = "AppleWindow WPD STA";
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

    public static List<PhoneFolder> FindDcimFolders()
    {
        EnsureDevice();
        var dcim = new List<PhoneFolder>();
        var fallback = new List<PhoneFolder>();
        int visited = 0;
        WalkForRoots(DeviceRoot, _deviceName, 0, dcim, fallback, ref visited);

        if (dcim.Count > 0)
        {
            LastScanDiagnostics = $"WPD: {_deviceName}. Найдены папки DCIM: {dcim.Count}. Проверено объектов: {visited}.";
            return dcim;
        }

        if (fallback.Count > 0)
        {
            LastScanDiagnostics = $"WPD: {_deviceName}. DCIM не найдена, используем Internal Storage. Проверено объектов: {visited}.";
            return fallback;
        }

        LastScanDiagnostics = $"WPD обнаружил {_deviceName}, но не нашёл DCIM или Internal Storage. Проверено объектов: {visited}.";
        return new List<PhoneFolder>();
    }

    private static void EnsureDevice()
    {
        if (_device is not null && _content is not null) return;

        var manager = new PortableDeviceManager();
        manager.RefreshDeviceList();

        // The WPD type library exposes GetDevices with an incorrect ref-string
        // signature unless the generated interop assembly is patched in the build.
        // The first call passes a true null array and returns the full device count.
        uint count = 0;
        manager.GetDevices(null, ref count);
        if (count == 0)
            throw new IOException("WPD не обнаружил подключённых портативных устройств. Разблокируйте iPhone и проверьте кабель.");

        string[] ids = new string[checked((int)count)];
        uint retrieved = count;
        manager.GetDevices(ids, ref retrieved);
        if (retrieved < count)
            Array.Resize(ref ids, checked((int)retrieved));

        var candidates = new List<string>();
        var candidateFailures = new List<string>();
        foreach (string id in ids.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            PortableDeviceClass? candidate = null;
            try
            {
                candidate = new PortableDeviceClass();
                var clientInfo = (IPortableDeviceValues)new PortableDeviceTypesLib.PortableDeviceValuesClass();
                var clientNameKey = new _tagpropertykey
                {
                    fmtid = new Guid(0x204D9F0C, 0x2292, 0x4080, 0x9F, 0x42, 0x40, 0x66, 0x4E, 0x70, 0xF8, 0x59),
                    pid = 2
                };
                var desiredAccessKey = clientNameKey; desiredAccessKey.pid = 9;
                var shareModeKey = clientNameKey; shareModeKey.pid = 10;
                var qosKey = clientNameKey; qosKey.pid = 8;
                clientInfo.SetStringValue(ref clientNameKey, "AppleWindow WPD Pilot");
                clientInfo.SetUnsignedIntegerValue(ref desiredAccessKey, 0x80000000);
                clientInfo.SetUnsignedIntegerValue(ref shareModeKey, 0x00000003);
                clientInfo.SetUnsignedIntegerValue(ref qosKey, 0x00020000);

                candidate.Open(id, clientInfo);
                candidate.Content(out var content);
                content.Properties(out var properties);
                properties.GetValues(DeviceRoot, null, out var values);

                string friendlyName = "";
                try { var friendlyNameKey = DeviceFriendlyNameKey; values.GetStringValue(ref friendlyNameKey, out friendlyName); } catch { }
                string identity = friendlyName + " " + id;
                candidates.Add(string.IsNullOrWhiteSpace(friendlyName) ? id : friendlyName);

                if (identity.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
                    identity.Contains("Apple", StringComparison.OrdinalIgnoreCase) ||
                    id.Contains("VID_05AC", StringComparison.OrdinalIgnoreCase))
                {
                    _device = candidate;
                    _content = content;
                    _properties = properties;
                    _deviceName = string.IsNullOrWhiteSpace(friendlyName) ? "Apple iPhone" : friendlyName;
                    return;
                }

                candidate.Close();
                Marshal.ReleaseComObject(candidate);
            }
            catch (Exception ex)
            {
                candidateFailures.Add(ex.GetType().Name + " 0x" + ex.HResult.ToString("X8") + ": " + ex.Message);
                try { candidate?.Close(); } catch { }
                if (candidate is not null) try { Marshal.ReleaseComObject(candidate); } catch { }
            }
        }

        throw new IOException("WPD не нашёл Apple iPhone. Обнаруженные устройства: " +
            (candidates.Count == 0 ? "нет доступных WPD-устройств" : string.Join("; ", candidates.Take(8))) +
            (candidateFailures.Count == 0 ? "" : ". Ошибки открытия: " + string.Join(" | ", candidateFailures.Take(4))) +
            ". Убедитесь, что iPhone разблокирован и на нём подтверждено доверие этому компьютеру.");
    }

    private static WpdObject ReadObject(string objectId)
    {
        _properties!.GetValues(objectId, null, out var values);

        string name = objectId;
        try { var nameKey = ObjectNameKey; values.GetStringValue(ref nameKey, out name); } catch { }
        if (string.IsNullOrWhiteSpace(name)) name = objectId;

        Guid contentType = Guid.Empty;
        try { var contentTypeKey = ObjectContentTypeKey; values.GetGuidValue(ref contentTypeKey, out contentType); } catch { }
        bool isFolder = contentType == FolderContentType || contentType == FunctionalContentType;

        // WPD_OBJECT_NAME is a display name and may omit the real file extension.
        // WPD_OBJECT_ORIGINAL_FILE_NAME carries the underlying filename from iPhone.
        if (!isFolder)
        {
            string originalFileName = "";
            try
            {
                var originalNameKey = ObjectOriginalFileNameKey;
                values.GetStringValue(ref originalNameKey, out originalFileName);
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(originalFileName) &&
                (Path.HasExtension(originalFileName) || !Path.HasExtension(name)))
                name = Path.GetFileName(originalFileName);
        }

        long size = 0;
        try
        {
            var sizeKey = ObjectSizeKey;
            values.GetUnsignedLargeIntegerValue(ref sizeKey, out ulong rawSize);
            size = rawSize > long.MaxValue ? 0 : (long)rawSize;
        }
        catch { }

        return new WpdObject(objectId, name, isFolder, size);
    }

    private static IEnumerable<WpdObject> EnumerateChildren(string parentId)
    {
        _content!.EnumObjects(0, parentId, null, out var objectIds);
        uint fetched = 0;
        do
        {
            objectIds.Next(1, out string objectId, ref fetched);
            if (fetched > 0 && !string.IsNullOrWhiteSpace(objectId))
                yield return ReadObject(objectId);
        } while (fetched > 0);
    }

    private static void WalkForRoots(string parentId, string path, int depth,
        List<PhoneFolder> dcim, List<PhoneFolder> fallback, ref int visited)
    {
        if (depth > 12) return;
        foreach (var item in EnumerateChildren(parentId))
        {
            visited++;
            string childPath = path + "\\" + item.Name;
            if (!item.IsFolder) continue;

            if (item.Name.Equals("DCIM", StringComparison.OrdinalIgnoreCase))
            {
                dcim.Add(new PhoneFolder(item.Id, childPath));
                continue;
            }
            if (item.Name.Equals("Internal Storage", StringComparison.OrdinalIgnoreCase))
                fallback.Add(new PhoneFolder(item.Id, childPath));

            WalkForRoots(item.Id, childPath, depth + 1, dcim, fallback, ref visited);
        }
    }

    public static CopyResult CopyDcim(List<PhoneFolder> sources, string destination, IProgress<CopyProgress> progress)
    {
        EnsureDevice();
        var pending = new List<PendingWpdFile>();
        var errors = new List<string>();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string root = Path.GetFullPath(destination);
        foreach (var source in sources)
        {
            string rootName = source.Name.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? "";
            // Internal Storage is a virtual WPD container, not a real folder to reproduce.
            // Copy its real child folders directly into the user's chosen destination.
            // Keep the meaningful DCIM folder name when WPD exposes DCIM directly.
            string targetRoot = rootName.Equals("Internal Storage", StringComparison.OrdinalIgnoreCase)
                ? root
                : Path.Combine(root, Sanitize(string.IsNullOrWhiteSpace(rootName) ? "DCIM" : rootName));
            CollectFiles((string)source.ShellFolder, targetRoot, pending, reserved, errors, 0);
        }

        int copied = 0, skipped = 0;
        long totalBytes = pending.Sum(x => Math.Max(0, x.ExpectedSize));
        long completedBytes = 0;
        var clock = Stopwatch.StartNew();
        // Временные данные не должны засорять выбранную пользователем папку.
        // Рабочая сессия хранится в системном TEMP и удаляется после успешной передачи.
        string stagingParent = Path.Combine(Path.GetTempPath(), "AppleWindow", "WPD");
        Directory.CreateDirectory(stagingParent);
        string stagingRoot = Path.Combine(stagingParent, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingRoot);

        // Удаляем только старый пустой каталог предыдущих версий.
        string legacyStagingRoot = Path.Combine(root, ".AppleWindow-WPD-Transfer");
        try {
            if (Directory.Exists(legacyStagingRoot) &&
                !Directory.EnumerateFileSystemEntries(legacyStagingRoot).Any())
                Directory.Delete(legacyStagingRoot);
        } catch { }

        bool retainedFailures = false;

        for (int i = 0; i < pending.Count; i++)
        {
            var file = pending[i];
            Directory.CreateDirectory(file.TargetDirectory);
            if (File.Exists(file.FinalPath)) { skipped++; completedBytes += file.ExpectedSize; continue; }

            string tempPath = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N") + ".partial");
            long fileBytes = 0;
            try
            {
                _content!.Transfer(out var resources);
                uint optimal = 0;
                var resourceKey = ResourceDefaultKey;
                resources.GetStream(file.Id, ref resourceKey, 0, ref optimal, out var rawStream);
                ComIStream sourceStream = (ComIStream)rawStream;
                int bufferSize = (int)Math.Clamp(optimal == 0 ? 256 * 1024 : optimal, 16 * 1024, 1024 * 1024);
                byte[] buffer = new byte[bufferSize];
                IntPtr readCount = Marshal.AllocHGlobal(sizeof(int));

                try
                {
                    using var output = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize, FileOptions.SequentialScan);
                    while (true)
                    {
                        Marshal.WriteInt32(readCount, 0);
                        sourceStream.Read(buffer, buffer.Length, readCount);
                        int read = Marshal.ReadInt32(readCount);
                        if (read <= 0) break;
                        output.Write(buffer, 0, read);
                        fileBytes += read;
                        long allBytes = completedBytes + fileBytes;
                        double speed = clock.Elapsed.TotalSeconds > 0 ? allBytes / clock.Elapsed.TotalSeconds : 0;
                        string sizeText = file.ExpectedSize > 0
                            ? $"{FormatSize(fileBytes)} / {FormatSize(file.ExpectedSize)}"
                            : FormatSize(fileBytes);
                        int percent = totalBytes > 0
                            ? (int)Math.Clamp(allBytes * 100.0 / totalBytes, 0, 99)
                            : (int)((i + 0.5) * 100 / Math.Max(1, pending.Count));
                        string eta = totalBytes > 0 && speed > 0
                            ? $" | Осталось ~{TimeSpan.FromSeconds(Math.Max(0, totalBytes - allBytes) / speed):hh\\:mm\\:ss}"
                            : "";
                        progress.Report(new CopyProgress(
                            $"WPD {i + 1}/{pending.Count}: {file.Name} | {sizeText} | {FormatSize((long)speed)}/с{eta}",
                            percent));
                    }
                    output.Flush(true);
                }
                finally
                {
                    Marshal.FreeHGlobal(readCount);
                    try { Marshal.ReleaseComObject(sourceStream); } catch { }
                    try { Marshal.ReleaseComObject(rawStream); } catch { }
                    try { Marshal.ReleaseComObject(resources); } catch { }
                }

                if (file.ExpectedSize > 0 && fileBytes != file.ExpectedSize)
                    throw new IOException($"Размер не совпал: получено {fileBytes}, ожидалось {file.ExpectedSize} байт.");

                File.Move(tempPath, file.FinalPath, false);
                copied++;
                completedBytes += fileBytes;
            }
            catch (Exception ex)
            {
                string? retainedPath = null;
                if (File.Exists(tempPath))
                {
                    string retained = Path.ChangeExtension(tempPath, ".failed");
                    try {
                        File.Move(tempPath, retained, true);
                        retainedPath = retained;
                        retainedFailures = true;
                    } catch { }
                }
                errors.Add(file.Name + ": " + ex.Message +
                    (retainedPath is not null ? " Временный файл сохранён для диагностики: " + retainedPath : ""));
            }
        }

        // Успешная сессия удаляется целиком. При ошибках сохраняем только .failed
        // в системном TEMP, чтобы их можно было изучить, не засоряя папку назначения.
        if (!retainedFailures) {
            try { if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true); } catch { }
            try {
                if (Directory.Exists(stagingParent) &&
                    !Directory.EnumerateFileSystemEntries(stagingParent).Any())
                    Directory.Delete(stagingParent);
            } catch { }
        }

        progress.Report(new CopyProgress($"Передача WPD завершена: {copied} файлов.", 100));
        return new CopyResult(copied, skipped, errors);
    }

    private static void CollectFiles(string parentId, string targetDirectory, List<PendingWpdFile> pending,
        HashSet<string> reserved, List<string> errors, int depth)
    {
        if (depth > 20) return;
        foreach (var item in EnumerateChildren(parentId))
        {
            try
            {
                string safeName = Sanitize(item.Name);
                if (item.IsFolder)
                {
                    // Flatten the iPhone's virtual camera-roll folders: copy every media file
                    // directly into the user's chosen destination instead of reproducing names
                    // such as "o18" or "100APPLE". Duplicate filenames receive a suffix below.
                    CollectFiles(item.Id, targetDirectory, pending, reserved, errors, depth + 1);
                    continue;
                }

                string finalPath = Path.Combine(targetDirectory, safeName);
                string uniquePath = finalPath;
                int suffix = 1;
                while (!reserved.Add(uniquePath))
                {
                    string dir = Path.GetDirectoryName(finalPath)!;
                    string name = Path.GetFileNameWithoutExtension(finalPath);
                    string ext = Path.GetExtension(finalPath);
                    uniquePath = Path.Combine(dir, $"{name} ({suffix++}){ext}");
                }
                pending.Add(new PendingWpdFile(item.Id, safeName, targetDirectory, uniquePath, item.Size));
            }
            catch (Exception ex) { errors.Add(item.Name + ": " + ex.Message); }
        }
    }

    private static string Sanitize(string name)
    {
        foreach (char invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        name = name.Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(name) ? "unnamed" : name;
    }

    private static string FormatSize(long bytes)
    {
        string[] units = { "Б", "КБ", "МБ", "ГБ", "ТБ" };
        double value = Math.Max(0, bytes);
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
}
