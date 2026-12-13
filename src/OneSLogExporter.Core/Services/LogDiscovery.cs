using OneSLogExporter.Core.Parsers;

namespace OneSLogExporter.Core.Services;

/// <summary>
/// Файл ЖР, найденный при обходе: размер и время изменения из листинга каталога, словарь 1Cv8.lgf своей базы.
/// </summary>
public sealed record EventLogFileEntry(string FilePath, long Length, DateTime LastWriteTime, string? DictionaryPath);

public sealed record TechLogFileEntry(string FilePath, string ProcessName, string ProcessId, long Length);

/// <summary>
/// Универсальный сервис гибкого поиска файлов логов 1С (Журнала Регистрации и Технологического Журнала),
/// полностью независимый от структуры каталогов, с поддержкой одиночных файлов и произвольной вложенности.
/// </summary>
public static class LogDiscovery
{
    private static readonly EnumerationOptions SafeRecurseOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = true,
        MatchCasing = MatchCasing.CaseInsensitive
    };

    private static readonly EnumerationOptions SafeTopOnlyOptions = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        MatchCasing = MatchCasing.CaseInsensitive
    };

    private static readonly EnumerationOptions JournalDirectoryOptions = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false
    };

    /// <summary>
    /// Файл дампа JSON: *.json, *.jsonl, *.ndjson (построчный JSON, массив или форматированный текст).
    /// </summary>
    public static bool IsJsonFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;

        var extension = Path.GetExtension(path.AsSpan());
        return extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jsonl", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".ndjson", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Гибкий поиск файлов Технологического Журнала:
    /// - Если передан путь к файлу — возвращает его независимо от расширения и папки.
    /// - Если передан каталог — ищет *.log и *.txt файлы на любой глубине вложенности.
    /// - Если задан maxAgeHours > 0 — фильтрует файлы по времени последнего изменения.
    /// </summary>
    public static IEnumerable<(string FilePath, string ProcessName, string ProcessId, string FolderName)> FindTechLogFiles(string rootPath, int maxAgeHours = 0)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) yield break;

        // 1. Одиночный файл
        if (File.Exists(rootPath))
        {
            if (IsJsonFile(rootPath))
            {
                var folder = Path.GetFileName(Path.GetDirectoryName(rootPath) ?? "") ?? "dump";
                yield return (rootPath, "dump", "", folder);
                yield break;
            }
            var (pName, pId) = ParseProcessInfo(rootPath);
            var folderName = Path.GetFileName(Path.GetDirectoryName(rootPath) ?? "") ?? "default";
            yield return (rootPath, pName, pId, folderName);
            yield break;
        }

        if (!Directory.Exists(rootPath)) yield break;

        var cutoffUtc = maxAgeHours > 0 ? DateTime.UtcNow.AddHours(-maxAgeHours) : DateTime.MinValue;

        // 2. Каталог: рекурсивный поиск *.log
        List<string> foundFiles = [];
        try
        {
            foundFiles.AddRange(Directory.EnumerateFiles(rootPath, "*.log", SafeRecurseOptions));
        }
        catch
        {
            try { foundFiles.AddRange(Directory.EnumerateFiles(rootPath, "*.log", SafeTopOnlyOptions)); } catch { }
        }

        // Если *.log не найдены, пробуем искать *.txt, затем *.json
        if (foundFiles.Count == 0)
        {
            try
            {
                foundFiles.AddRange(Directory.EnumerateFiles(rootPath, "*.txt", SafeRecurseOptions));
            }
            catch { }
        }
        if (foundFiles.Count == 0)
        {
            try
            {
                foundFiles.AddRange(Directory.EnumerateFiles(rootPath, "*", SafeRecurseOptions).Where(f => IsJsonFile(f)));
            }
            catch { }
        }

        foreach (var file in foundFiles)
        {
            if (maxAgeHours > 0)
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoffUtc)
                        continue;
                }
                catch { }
            }

            var (pName, pId) = ParseProcessInfo(file);
            var parentDir = Path.GetDirectoryName(file);
            var dirName = !string.IsNullOrEmpty(parentDir) ? Path.GetFileName(parentDir) : "default";
            yield return (file, pName, pId, dirName);
        }
    }

    public static IEnumerable<TechLogFileEntry> FindTechLogFileEntries(string rootPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        FileAttributes attributes;
        try
        {
            attributes = File.GetAttributes(rootPath);
        }
        catch (FileNotFoundException) { yield break; }
        catch (DirectoryNotFoundException) { yield break; }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            var file = new FileInfo(rootPath);
            var (name, id) = IsJsonFile(rootPath) ? ("dump", "") : ParseProcessInfo(rootPath, isFile: true);
            ct.ThrowIfCancellationRequested();
            yield return new TechLogFileEntry(rootPath, name, id, ReadLength(file));
            yield break;
        }

        // Учитываем приоритет форматов за один проход по каталогам.
        var files = new List<FileInfo>();
        var textFiles = new List<FileInfo>();
        var dumps = new List<FileInfo>();

        var pending = new Stack<(DirectoryInfo Directory, int Links, bool IsRoot)>();
        pending.Push((new DirectoryInfo(rootPath), 0, true));
        while (pending.TryPop(out var node))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var item in node.Directory.EnumerateFileSystemInfos("*", JournalDirectoryOptions))
                {
                    ct.ThrowIfCancellationRequested();
                    if (item is DirectoryInfo directory)
                    {
                        var isLink = (directory.Attributes & FileAttributes.ReparsePoint) != 0;
                        if (!isLink || node.Links < MaxLinkDepth)
                            pending.Push((directory, node.Links + (isLink ? 1 : 0), false));
                    }
                    else if (item is FileInfo file)
                    {
                        var extension = Path.GetExtension(file.Name.AsSpan());
                        if (extension.Equals(".log", StringComparison.OrdinalIgnoreCase))
                        {
                            if (!IsClusterRegistrySegment(file) || HasTechLogHeader(file))
                                files.Add(file);
                        }
                        else if (files.Count == 0)
                        {
                            if (extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
                                textFiles.Add(file);
                            else if (IsJsonFile(file.Name))
                                dumps.Add(file);
                        }
                    }
                }
            }
            catch (Exception ex) when (!node.IsRoot && (ex is IOException or UnauthorizedAccessException)) { }
        }

        var selected = files.Count > 0 ? files : textFiles.Count > 0 ? textFiles : dumps;
        foreach (var file in selected)
        {
            ct.ThrowIfCancellationRequested();
            var (name, id) = ParseProcessInfo(file.FullName, isFile: true);
            yield return new TechLogFileEntry(file.FullName, name, id, ReadLength(file));
        }

        static long ReadLength(FileInfo file)
        {
            try { return file.Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        }
    }

    private static bool HasTechLogHeader(FileInfo file)
    {
        try
        {
            using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            Span<char> prefix = stackalloc char[256];
            var count = reader.Read(prefix);
            return TechLogParser.HasRecordHeader(prefix[..count]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool IsClusterRegistrySegment(FileInfo file)
    {
        var stem = Path.GetFileNameWithoutExtension(file.Name.AsSpan());
        if (stem.Length != 8 || stem.IndexOfAnyExceptInRange('0', '9') >= 0 ||
            DateTime.TryParseExact(stem, "yyMMddHH", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _))
            return false;

        // Сегменты реестра кластера 1С имеют порядковые номера вместо времени ТЖ.
        return System.Text.RegularExpressions.Regex.IsMatch(file.FullName.Replace(Path.DirectorySeparatorChar, '/'), @"(?:^|/)reg_[0-9]+/",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }

    /// <summary>
    /// Извлечение имени процесса и ID процесса из пути к файлу или каталогу.
    /// Анализирует имя файла, имя родительской папки и цепочку предков.
    /// </summary>
    public static (string ProcessName, string ProcessId) ParseProcessInfo(string path) =>
        ParseProcessInfo(path, File.Exists(path));

    private static (string ProcessName, string ProcessId) ParseProcessInfo(string path, bool isFile)
    {
        if (string.IsNullOrWhiteSpace(path)) return ("rphost", "");

        // 1. Проверяем имя файла (например "rphost_1234_26083114.log", "rphost_1234.log")
        if (isFile || path.Contains('.'))
        {
            var fileName = Path.GetFileNameWithoutExtension(path);
            var fileMatch = System.Text.RegularExpressions.Regex.Match(
                fileName,
                @"(rphost|rmngr|ragent|1cv8c?|crserver|ras|common|tlock|excp)(?:_(\d+))?",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

            if (fileMatch.Success)
            {
                return (fileMatch.Groups[1].Value.ToLowerInvariant(), fileMatch.Groups[2].Success ? fileMatch.Groups[2].Value : "");
            }
        }

        // 2. Проверяем каталог файла или переданный каталог
        var currentDir = isFile ? Path.GetDirectoryName(path) : path;
        var depth = 0;

        while (!string.IsNullOrEmpty(currentDir) && depth < 4)
        {
            var dirName = Path.GetFileName(currentDir);
            if (!string.IsNullOrEmpty(dirName))
            {
                // Стандартный шаблон 1С: rphost_1234
                if (dirName.Contains('_'))
                {
                    var parts = dirName.Split('_', 2);
                    return (parts[0], parts.Length > 1 ? parts[1] : "");
                }

                // Именованные каталоги: COMMON, TLOCK, EXCP, etc.
                var dirMatch = System.Text.RegularExpressions.Regex.Match(
                    dirName,
                    @"^(rphost|rmngr|ragent|1cv8c?|crserver|ras|common|tlock|excp)$",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                if (dirMatch.Success)
                {
                    return (dirMatch.Groups[1].Value.ToLowerInvariant(), "");
                }
            }

            currentDir = Path.GetDirectoryName(currentDir);
            depth++;
        }

        // Если имя каталога не стандартное (например, "Desktop", "Logs", "Temp"), берем имя каталога
        var fallbackDir = File.Exists(path) ? Path.GetFileName(Path.GetDirectoryName(path) ?? "") : Path.GetFileName(path);
        return (!string.IsNullOrEmpty(fallbackDir) ? fallbackDir : "rphost", "");
    }

    /// <summary>
    /// Глубокий интеллектуальный поиск словаря 1Cv8.lgf:
    /// - Проверяет сам путь (если указан прямо на 1Cv8.lgf).
    /// - Проверяет текущую директорию и все ее подкаталоги.
    /// - Ищет вверх по иерархии (в родительских каталогах и соседних папках 1Cv8Log).
    /// </summary>
    public static string? FindEventLogDictionary(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath)) return null;

        // 1. Передан непосредственно файл словаря
        if (File.Exists(rootPath) && Path.GetFileName(rootPath).Equals("1Cv8.lgf", StringComparison.OrdinalIgnoreCase))
        {
            return rootPath;
        }

        var startDir = File.Exists(rootPath) ? Path.GetDirectoryName(rootPath) : rootPath;
        if (string.IsNullOrEmpty(startDir) || !Directory.Exists(startDir)) return null;

        // 2. Проверяем словарь прямо в текущей папке и в подпапке 1Cv8Log
        var directLgf = Path.Combine(startDir, "1Cv8.lgf");
        if (File.Exists(directLgf)) return directLgf;

        var directLogDirLgf = Path.Combine(startDir, "1Cv8Log", "1Cv8.lgf");
        if (File.Exists(directLogDirLgf)) return directLogDirLgf;

        // 3. Рекурсивный поиск во всех подкаталогах
        try
        {
            var subLgf = Directory.EnumerateFiles(startDir, "1Cv8.lgf", SafeRecurseOptions).FirstOrDefault();
            if (subLgf != null) return subLgf;
        }
        catch { }

        // 4. Поиск вверх по иерархии предков (до 4 уровней вверх)
        var ancestor = Path.GetDirectoryName(startDir);
        var level = 0;
        while (!string.IsNullOrEmpty(ancestor) && Directory.Exists(ancestor) && level < 4)
        {
            // Проверяем 1Cv8.lgf в самом предке
            var ancestorLgf = Path.Combine(ancestor, "1Cv8.lgf");
            if (File.Exists(ancestorLgf)) return ancestorLgf;

            // Проверяем соседние папки 1Cv8Log
            var siblingLogDir = Path.Combine(ancestor, "1Cv8Log", "1Cv8.lgf");
            if (File.Exists(siblingLogDir)) return siblingLogDir;

            ancestor = Path.GetDirectoryName(ancestor);
            level++;
        }

        return null;
    }

    /// <summary>
    /// Гибкий поиск файлов событий Журнала Регистрации:
    /// - Если передан одиночный файл (не 1Cv8.lgf) — возвращает его (для .lgx находит парный .lgp).
    /// - Если передан 1Cv8.lgf — ищет все файлы *.lgp и *.lgd в каталоге словаря и подкаталогах.
    /// - Если передан каталог — ищет все *.lgp и *.lgd файлы на любой глубине вложенности.
    /// </summary>
    public static IEnumerable<string> FindEventLogFiles(string rootPath, string targetFileName = "")
    {
        if (string.IsNullOrWhiteSpace(rootPath)) yield break;

        // 1. Одиночный файл
        if (File.Exists(rootPath))
        {
            if (IsJsonFile(rootPath))
            {
                yield return rootPath;
                yield break;
            }
            // Если передан индексный файл .lgx, пробуем найти парный файл данных .lgp
            if (Path.GetExtension(rootPath).Equals(".lgx", StringComparison.OrdinalIgnoreCase))
            {
                var companionLgp = Path.ChangeExtension(rootPath, ".lgp");
                if (File.Exists(companionLgp))
                {
                    yield return companionLgp;
                    yield break;
                }
            }

            // Если передан именно 1Cv8.lgf, ищем .lgp/.lgd в его каталоге
            if (Path.GetFileName(rootPath).Equals("1Cv8.lgf", StringComparison.OrdinalIgnoreCase))
            {
                var dictDir = Path.GetDirectoryName(rootPath);
                if (!string.IsNullOrEmpty(dictDir) && Directory.Exists(dictDir))
                {
                    foreach (var f in FindEventLogInDirectory(dictDir, targetFileName))
                    {
                        yield return f;
                    }
                }
                yield break;
            }

            // Передан любой файл событий (.lgp, .lgd, .txt или любой другой)
            yield return rootPath;
            yield break;
        }

        if (!Directory.Exists(rootPath)) yield break;

        // 2. Каталог
        foreach (var f in FindEventLogInDirectory(rootPath, targetFileName))
        {
            yield return f;
        }
    }

    private static IEnumerable<string> FindEventLogInDirectory(string dirPath, string targetFileName)
    {
        if (!string.IsNullOrEmpty(targetFileName))
        {
            var directFile = Path.Combine(dirPath, targetFileName);
            if (File.Exists(directFile))
            {
                yield return directFile;
                yield break;
            }

            string? foundTarget = null;
            try
            {
                foundTarget = Directory.EnumerateFiles(dirPath, targetFileName, SafeRecurseOptions).FirstOrDefault();
            }
            catch { }

            if (foundTarget != null)
            {
                yield return foundTarget;
                yield break;
            }
        }

        // Поиск файлов баз SQLite (.lgd)
        List<string> foundFiles = [];
        try
        {
            foundFiles.AddRange(Directory.EnumerateFiles(dirPath, "*.lgd", SafeRecurseOptions));
        }
        catch { }

        // Поиск классических файлов событий (.lgp)
        try
        {
            foundFiles.AddRange(Directory.EnumerateFiles(dirPath, "*.lgp", SafeRecurseOptions));
        }
        catch
        {
            try
            {
                foundFiles.AddRange(Directory.EnumerateFiles(dirPath, "*.lgp", SafeTopOnlyOptions));
            }
            catch { }
        }

        foreach (var file in foundFiles)
        {
            yield return file;
        }
    }

    /// <summary>
    /// Извлечение даты из имени файла ЖР 1С (YYYYMMDDHHmmss.lgp).
    /// </summary>
    public static DateTime? TryExtractEventLogFileDate(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        var m = System.Text.RegularExpressions.Regex.Match(name, @"(?<!\d)(20\d{2})(\d{2})(\d{2})");
        if (m.Success &&
            int.TryParse(m.Groups[1].Value, out var yyyy) &&
            int.TryParse(m.Groups[2].Value, out var mm) && mm is >= 1 and <= 12 &&
            int.TryParse(m.Groups[3].Value, out var dd) && dd is >= 1 and <= 31)
        {
            try { return new DateTime(yyyy, mm, dd); } catch { }
        }
        try { return File.GetLastWriteTime(filePath).Date; } catch { return null; }
    }

    /// <summary>
    /// Интеллектуальная фильтрация файлов ЖР 1С (.lgp) по интервалу времени [filterFrom, filterTo].
    /// В 1С каждый файл .lgp покрывает интервал от даты в имени файла до даты начала следующего файла.
    /// </summary>
    public static List<string> FilterEventLogFilesByDate(IEnumerable<string> files, DateTime? filterFrom, DateTime? filterTo)
    {
        var fileList = files.ToList();
        if (!filterFrom.HasValue && !filterTo.HasValue)
            return fileList.OrderByDescending(f => TryExtractEventLogFileDate(f) ?? DateTime.MinValue).ToList();

        if (fileList.Count <= 1)
            return fileList;

        var minDate = filterFrom?.Date ?? DateTime.MinValue;
        var maxDate = filterTo.HasValue ? filterTo.Value.Date.AddDays(1).AddTicks(-1) : DateTime.MaxValue;

        var parsed = fileList.Select(f => (File: f, Date: TryExtractEventLogFileDate(f))).ToList();

        if (parsed.All(p => !p.Date.HasValue))
            return fileList;

        var sorted = parsed.OrderBy(p => p.Date ?? DateTime.MinValue).ToList();
        var selected = new List<string>();

        for (int i = 0; i < sorted.Count; i++)
        {
            var cur = sorted[i];
            if (!cur.Date.HasValue)
            {
                selected.Add(cur.File);
                continue;
            }

            var start = cur.Date.Value;
            var end = (i + 1 < sorted.Count && sorted[i + 1].Date.HasValue)
                ? sorted[i + 1].Date!.Value
                : DateTime.MaxValue;

            if (start <= maxDate && end >= minDate)
            {
                selected.Add(cur.File);
            }
        }

        var result = selected.Count > 0 ? selected : fileList;
        return result.OrderByDescending(f => TryExtractEventLogFileDate(f) ?? DateTime.MinValue).ToList();
    }

    private const int MaxScanDepth = 32;
    private const int MaxLinkDepth = 2;
    private const int ScanParallelism = 8;

    /// <summary>Каталоги кластера с тысячами файлов, где журнала регистрации не бывает: полнотекстовый индекс и данные сеансов.</summary>
    private static bool IsServiceDirectory(string name)
        => name.Equals("1Cv8FTxt", StringComparison.OrdinalIgnoreCase) ||
           name.StartsWith("snccntx", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Поиск файлов ЖР за один проход по каталогу: размер и время изменения берутся из листинга,
    /// каждому файлу сопоставляется словарь 1Cv8.lgf своей базы. Правила для одиночных файлов те же,
    /// что у <see cref="FindEventLogFiles"/>. На сетевой папке кластера это один запрос на каталог
    /// вместо нескольких полных обходов и запроса на каждый файл.
    /// </summary>
    public static List<EventLogFileEntry> ScanEventLogFiles(
        string rootPath,
        IProgress<(int Directories, int Files)>? progress = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(rootPath)) return [];

        FileAttributes attributes;
        try { attributes = File.GetAttributes(rootPath); }
        catch (FileNotFoundException) { return []; }
        catch (DirectoryNotFoundException) { return []; }

        if ((attributes & FileAttributes.Directory) == 0)
        {
            if (IsJsonFile(rootPath))
                return [CreateSingleEntry(rootPath, null)];

            if (Path.GetExtension(rootPath).Equals(".lgx", StringComparison.OrdinalIgnoreCase))
            {
                var companionLgp = Path.ChangeExtension(rootPath, ".lgp");
                if (File.Exists(companionLgp))
                    return [CreateSingleEntry(companionLgp, FindEventLogDictionary(companionLgp))];
            }

            if (Path.GetFileName(rootPath).Equals("1Cv8.lgf", StringComparison.OrdinalIgnoreCase))
            {
                var dictDir = Path.GetDirectoryName(rootPath);
                return !string.IsNullOrEmpty(dictDir) && Directory.Exists(dictDir)
                    ? ScanEventLogDirectory(dictDir, progress, ct)
                    : [];
            }

            return [CreateSingleEntry(rootPath, FindEventLogDictionary(rootPath))];
        }

        return ScanEventLogDirectory(rootPath, progress, ct);
    }

    private static EventLogFileEntry CreateSingleEntry(string filePath, string? dictionaryPath)
    {
        long length = 0;
        var lastWrite = DateTime.MinValue;
        try
        {
            var info = new FileInfo(filePath);
            length = info.Length;
            lastWrite = info.LastWriteTime;
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        return new EventLogFileEntry(filePath, length, lastWrite, dictionaryPath);
    }

    private static List<EventLogFileEntry> ScanEventLogDirectory(
        string rootPath,
        IProgress<(int Directories, int Files)>? progress,
        CancellationToken ct)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var found = new List<(string Dir, FileInfo Info)>();
        var dictionaries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var gate = new Lock();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = ScanParallelism, CancellationToken = ct };
        var level = new List<(string Dir, int Depth, int Links)> { (root, 0, 0) };
        var directories = 0;

        // Уровень дерева читается параллельно: на сетевой папке время уходит на ожидание ответа по каждому каталогу
        while (level.Count > 0)
        {
            var next = new List<(string Dir, int Depth, int Links)>();

            Parallel.ForEach(level, parallel, node =>
            {
                var (dir, depth, links) = node;
                var subDirs = new List<(string Dir, int Depth, int Links)>();
                var files = new List<FileInfo>();
                string? dictionary = null;
                string? logDir = null;

                try
                {
                    foreach (var item in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", JournalDirectoryOptions))
                    {
                        if (ct.IsCancellationRequested) return;

                        if (item is DirectoryInfo)
                        {
                            if (IsServiceDirectory(item.Name)) continue;

                            // Каталог журнала бывает вынесен на другой диск ссылкой; вложенные ссылки не обходим — возможен цикл
                            var isLink = (item.Attributes & FileAttributes.ReparsePoint) != 0;
                            if (depth >= MaxScanDepth || (isLink && links >= MaxLinkDepth)) continue;

                            subDirs.Add((item.FullName, depth + 1, isLink ? links + 1 : links));
                            if (item.Name.Equals("1Cv8Log", StringComparison.OrdinalIgnoreCase))
                                logDir = item.FullName;
                            continue;
                        }

                        if (item is not FileInfo file) continue;

                        if (file.Name.Equals("1Cv8.lgf", StringComparison.OrdinalIgnoreCase))
                        {
                            dictionary = file.FullName;
                        }
                        else if (file.Extension.Equals(".lgp", StringComparison.OrdinalIgnoreCase) ||
                                 file.Extension.Equals(".lgd", StringComparison.OrdinalIgnoreCase))
                        {
                            files.Add(file);
                        }
                    }
                }
                catch (Exception ex) when (depth != 0 && (ex is IOException or UnauthorizedAccessException)) { }

                // У базы журнал лежит в 1Cv8Log; соседние каталоги (индексы, служебные данные) не просматриваем
                if (logDir is not null)
                    subDirs.RemoveAll(d => !d.Dir.Equals(logDir, StringComparison.OrdinalIgnoreCase));

                lock (gate)
                {
                    directories++;
                    next.AddRange(subDirs);
                    if (dictionary is not null) dictionaries[dir] = dictionary;
                    foreach (var file in files) found.Add((dir, file));
                    progress?.Report((directories, found.Count));
                }
            });

            ct.ThrowIfCancellationRequested();
            level = next;
        }

        found.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Info.FullName, b.Info.FullName));

        // Файл, в который 1С пишет прямо сейчас, показывается в листинге с устаревшим размером
        var openFiles = found
            .Where(f => f.Info.Extension.Equals(".lgp", StringComparison.OrdinalIgnoreCase))
            .GroupBy(f => f.Dir, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.MaxBy(f => f.Info.Name, StringComparer.OrdinalIgnoreCase).Info)
            .ToList();
        Parallel.ForEach(openFiles, parallel, info =>
        {
            try { info.Refresh(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        });
        ct.ThrowIfCancellationRequested();

        // Единственный словарь дерева годится, только если все файлы одной базы: чужой словарь даст неверные имена
        var singleDirectory = found.Select(f => f.Dir).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).Count() == 1;
        var singleDictionary = dictionaries.Count == 1 && singleDirectory ? dictionaries.Values.First() : null;
        string? outerDictionary = null;
        var outerResolved = false;
        var byDir = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var result = new List<EventLogFileEntry>(found.Count);

        foreach (var (dir, info) in found)
        {
            if (!byDir.TryGetValue(dir, out var dictionary))
            {
                dictionary = FindScannedDictionary(dir, root, dictionaries) ?? singleDictionary;
                if (dictionary is null)
                {
                    if (!outerResolved)
                    {
                        outerDictionary = FindDictionaryAbove(root);
                        outerResolved = true;
                    }
                    dictionary = outerDictionary;
                }
                byDir[dir] = dictionary;
            }

            long length = 0;
            var lastWrite = DateTime.MinValue;
            try
            {
                length = info.Length;
                lastWrite = info.LastWriteTime;
            }
            catch (IOException) { }

            result.Add(new EventLogFileEntry(info.FullName, length, lastWrite, dictionary));
        }

        return result;
    }

    /// <summary>Словарь в каталоге файла или у ближайшего предка в пределах обойдённого дерева.</summary>
    private static string? FindScannedDictionary(string dir, string root, Dictionary<string, string> dictionaries)
    {
        var current = dir;
        while (!string.IsNullOrEmpty(current))
        {
            if (dictionaries.TryGetValue(current, out var own)) return own;
            if (dictionaries.TryGetValue(Path.Combine(current, "1Cv8Log"), out var sibling)) return sibling;
            if (current.Equals(root, StringComparison.OrdinalIgnoreCase)) break;
            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    /// <summary>Словарь выше выбранного каталога (до 4 уровней), как в <see cref="FindEventLogDictionary"/>.</summary>
    private static string? FindDictionaryAbove(string root)
    {
        var ancestor = Path.GetDirectoryName(root);
        var level = 0;
        while (!string.IsNullOrEmpty(ancestor) && level < 4)
        {
            var ancestorLgf = Path.Combine(ancestor, "1Cv8.lgf");
            if (File.Exists(ancestorLgf)) return ancestorLgf;

            var siblingLgf = Path.Combine(ancestor, "1Cv8Log", "1Cv8.lgf");
            if (File.Exists(siblingLgf)) return siblingLgf;

            ancestor = Path.GetDirectoryName(ancestor);
            level++;
        }

        return null;
    }

    /// <summary>
    /// Отбор файлов ЖР по интервалу дат отдельно для каждого каталога (каждой базы): файл покрывает период
    /// от даты в своём имени до даты следующего файла того же каталога. При <paramref name="latestOnly"/>
    /// без дат от каждого каталога остаются файлы его последнего дня. Результат — от новых к старым.
    /// </summary>
    public static List<EventLogFileEntry> SelectEventLogFilesByDate(
        IReadOnlyList<EventLogFileEntry> files,
        DateTime? filterFrom,
        DateTime? filterTo,
        bool latestOnly)
    {
        var hasInterval = filterFrom.HasValue || filterTo.HasValue;
        var minDate = filterFrom?.Date ?? DateTime.MinValue;
        var maxDate = filterTo.HasValue ? filterTo.Value.Date.AddDays(1).AddTicks(-1) : DateTime.MaxValue;
        var selected = new List<(EventLogFileEntry Entry, DateTime Date, bool Dated)>();

        var groups = files
            .Select(f => (Entry: f, NameDate: TryExtractDateFromName(f.FilePath)))
            .Select(f => (f.Entry, Date: f.NameDate ?? f.Entry.LastWriteTime.Date, Dated: f.NameDate.HasValue))
            .GroupBy(f => Path.GetDirectoryName(f.Entry.FilePath) ?? string.Empty, StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            var sorted = group.OrderBy(f => f.Date).ToList();

            if (hasInterval)
            {
                // Файл без даты в имени (например, 1Cv8.lgd) хранит весь период — его отбирает сам разбор
                selected.AddRange(sorted.Where(f => !f.Dated));

                var dated = sorted.Where(f => f.Dated).ToList();
                for (int i = 0; i < dated.Count; i++)
                {
                    var end = i + 1 < dated.Count ? dated[i + 1].Date : DateTime.MaxValue;
                    if (dated[i].Date <= maxDate && end >= minDate)
                        selected.Add(dated[i]);
                }
            }
            else if (latestOnly)
            {
                var latest = sorted[^1].Date;
                selected.AddRange(sorted.Where(f => f.Date == latest));
            }
            else
            {
                selected.AddRange(sorted);
            }
        }

        return selected
            .OrderByDescending(f => f.Date)
            .ThenByDescending(f => f.Entry.FilePath, StringComparer.OrdinalIgnoreCase)
            .Select(f => f.Entry)
            .ToList();
    }

    private static DateTime? TryExtractDateFromName(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        var m = System.Text.RegularExpressions.Regex.Match(name, @"(?<!\d)(20\d{2})(\d{2})(\d{2})");
        if (m.Success &&
            int.TryParse(m.Groups[1].Value, out var yyyy) &&
            int.TryParse(m.Groups[2].Value, out var mm) && mm is >= 1 and <= 12 &&
            int.TryParse(m.Groups[3].Value, out var dd) && dd is >= 1 and <= 31)
        {
            try { return new DateTime(yyyy, mm, dd); } catch (ArgumentOutOfRangeException) { }
        }

        return null;
    }

    /// <summary>
    /// Автоматическое обнаружение информационных баз 1С в каталоге кластера серверов (например, reg_1541):
    /// Считывает файл реестра кластера 1CV8Clst.lst (или 1cv8ws.lst), извлекает сопоставление {GUID, Name}
    /// и находит персональные каталоги баз reg_1541/{GUID}/1Cv8Log и словари 1Cv8.lgf.
    /// </summary>
    public static List<DiscoveredInfobase> DiscoverInfobases(string clusterRoot)
    {
        var result = new List<DiscoveredInfobase>();
        if (string.IsNullOrWhiteSpace(clusterRoot) || !Directory.Exists(clusterRoot))
            return result;

        // 1. Ищем файлы реестра кластера: 1CV8Clst.lst, 1cv8ws.lst, *.lst
        var lstFiles = new List<string>();
        var directClst = Path.Combine(clusterRoot, "1CV8Clst.lst");
        if (File.Exists(directClst)) lstFiles.Add(directClst);

        try
        {
            lstFiles.AddRange(Directory.EnumerateFiles(clusterRoot, "*1cv8*.lst", SafeTopOnlyOptions));
            lstFiles.AddRange(Directory.EnumerateFiles(clusterRoot, "*.lst", SafeRecurseOptions));
        }
        catch { }

        var seenGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var baseEntries = new List<(string Guid, string Name)>();

        var guidNameRegex = new System.Text.RegularExpressions.Regex(
            @"\{""?([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})""?\s*,\s*""([^""]+)""",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        foreach (var lstFile in lstFiles.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var content = File.ReadAllText(lstFile);
                var matches = guidNameRegex.Matches(content);
                foreach (System.Text.RegularExpressions.Match match in matches)
                {
                    var guid = match.Groups[1].Value.ToLowerInvariant();
                    var name = match.Groups[2].Value.Trim();
                    if (!string.IsNullOrEmpty(name) && seenGuids.Add(guid))
                    {
                        baseEntries.Add((guid, name));
                    }
                }
            }
            catch { }
        }

        // 2. Для каждой найденной базы ищем её каталог и словарь
        foreach (var (guid, name) in baseEntries)
        {
            var directBaseDir = Path.Combine(clusterRoot, guid);
            string? targetDir = null;
            if (Directory.Exists(directBaseDir))
            {
                targetDir = directBaseDir;
            }
            else
            {
                try
                {
                    targetDir = Directory.EnumerateDirectories(clusterRoot, guid, SafeRecurseOptions).FirstOrDefault();
                }
                catch { }
            }

            if (targetDir != null && Directory.Exists(targetDir))
            {
                var logDir = Path.Combine(targetDir, "1Cv8Log");
                var effectiveDir = Directory.Exists(logDir) ? logDir : targetDir;
                var dictPath = FindEventLogDictionary(effectiveDir);
                result.Add(new DiscoveredInfobase(name, guid, effectiveDir, dictPath));
            }
        }

        return result;
    }

    /// <summary>
    /// Разрешение каталогов Журнала Регистрации для конкретной базы (или списка баз через запятую):
    /// Если указан databaseNameFilter (например, "demo_db"), сопоставляет имя с реестром кластера
    /// и возвращает персональный путь к её логам.
    /// </summary>
    public static List<DiscoveredInfobase> ResolveInfobases(string clusterRoot, string databaseNameFilter)
    {
        var all = DiscoverInfobases(clusterRoot);
        if (string.IsNullOrWhiteSpace(databaseNameFilter))
            return all;

        var names = databaseNameFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var targetSet = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);

        return all.Where(b => targetSet.Contains(b.Name)).ToList();
    }
}

/// <summary>
/// Информация об обнаруженной информационной базе 1С в кластере.
/// </summary>
public sealed record DiscoveredInfobase(string Name, string Guid, string DirectoryPath, string? DictionaryPath);
