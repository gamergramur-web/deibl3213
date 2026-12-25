using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace OptiPanel;

public partial class MainWindow : Window
{
    private sealed class Setting
    {
        public int Id { get; init; }
        public string Category { get; init; } = "";
        public string Name { get; init; } = "";
        public string Description { get; init; } = "";
        public string Hive { get; init; } = "HKCU";
        public string Key { get; init; } = "";
        public string ValueName { get; init; } = "";
        public string Target { get; init; } = "";
        public RegistryValueKind Kind { get; init; } = RegistryValueKind.DWord;
        public string Risk { get; init; } = "Низкий";
        public string Status { get; set; } = "Не проверено";
        public string FullPath => $@"{Hive}\{Key}\{ValueName}";
    }

    private sealed class Backup
    {
        public int Id { get; set; }
        public string Hive { get; set; } = "";
        public string Key { get; set; } = "";
        public string ValueName { get; set; } = "";
        public bool Existed { get; set; }
        public string Kind { get; set; } = "String";
        public string? Value { get; set; }
        public DateTime SavedAt { get; set; }
    }

    private readonly List<Setting> _all = BuildCatalog();
    private List<Backup> _backups = new();
    private Setting? _selected;

    // Защита от вызова обработчиков до полной инициализации окна.
    private bool _isInitializing = true;

    private readonly string _backupFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OptiPanel",
        "backups.json");

    public MainWindow()
    {
        InitializeComponent();

        // Сначала назначаем источник данных таблице.
        SettingsGrid.ItemsSource = _all;

        LoadBackups();

        // Заполняем категории.
        CategoryBox.Items.Clear();
        CategoryBox.Items.Add("Все разделы");

        foreach (var category in _all.Select(x => x.Category).Distinct())
        {
            CategoryBox.Items.Add(category);
        }

        // Выбираем первую категорию.
        CategoryBox.SelectedIndex = 0;

        // Теперь окно готово к обработке событий.
        _isInitializing = false;

        Filter();
        RefreshAll();

        Log("OptiPanel запущен. Исходные значения будут сохранены перед первым изменением.");

        if (!IsAdministrator())
        {
            Log("ВНИМАНИЕ: приложение запущено без прав администратора. Часть HKLM-настроек будет недоступна.");
        }
    }

    private static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static List<Setting> BuildCatalog()
    {
        var x = new List<Setting>();
        int n = 0;

        void Add(
            string cat,
            string name,
            string desc,
            string hive,
            string key,
            string value,
            string target,
            RegistryValueKind kind = RegistryValueKind.DWord,
            string risk = "Низкий")
        {
            x.Add(new Setting
            {
                Id = ++n,
                Category = cat,
                Name = name,
                Description = desc,
                Hive = hive,
                Key = key,
                ValueName = value,
                Target = target,
                Kind = kind,
                Risk = risk
            });
        }

        const string game = "Software\\Microsoft\\GameBar";
        const string gc = "System\\GameConfigStore";
        const string exp = "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced";
        const string desk = "Control Panel\\Desktop";
        const string mm = "Software\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile";

        Add("Игры", "Windows Game Mode", "Разрешает Windows применять игровой режим.", "HKCU", game, "AutoGameModeEnabled", "1");
        Add("Игры", "Game Mode policy", "Разрешает автоматическое включение Game Mode.", "HKCU", game, "AllowAutoGameMode", "1");
        Add("Игры", "Game Bar startup panel", "Скрывает стартовую панель Xbox Game Bar.", "HKCU", game, "ShowStartupPanel", "0");
        Add("Игры", "Game Bar Nexus", "Отключает открытие Game Bar через кнопку контроллера.", "HKCU", game, "UseNexusForGameBarEnabled", "0");
        Add("Игры", "Game DVR capture", "Отключает фоновую запись игрового процесса.", "HKCU", gc, "GameDVR_Enabled", "0");
        Add("Игры", "Game DVR FSE behavior", "Настройка поведения Fullscreen Optimizations для захвата.", "HKCU", gc, "GameDVR_FSEBehaviorMode", "2", risk: "Средний");
        Add("Игры", "Game DVR honor FSE", "Разрешает учитывать пользовательский режим FSE.", "HKCU", gc, "GameDVR_HonorUserFSEBehaviorMode", "1", risk: "Средний");
        Add("Игры", "Game DVR DXGI compatibility", "Настройка совместимости DXGI для игрового захвата.", "HKCU", gc, "GameDVR_DXGIHonorFSEWindowsCompatible", "1", risk: "Средний");
        Add("Игры", "Game DVR feature flags", "Отключает дополнительные флаги Game DVR.", "HKCU", gc, "GameDVR_EFSEFeatureFlags", "0", risk: "Средний");
        Add("Игры", "Game DVR policy", "Запрещает системную запись Game DVR для текущей конфигурации.", "HKLM", "SOFTWARE\\Policies\\Microsoft\\Windows\\GameDVR", "AllowGameDVR", "0", risk: "Средний");
        Add("Игры", "Game Bar tips", "Отключает подсказки Game Bar.", "HKCU", game, "ShowGameModeNotifications", "0");
        Add("Игры", "Game Bar recording indicator", "Отключает часть уведомлений панели записи.", "HKCU", game, "GameBarFadeOutTime", "0");

        Add("CPU / планировщик", "MMCSS system responsiveness", "Настройка доли CPU, резервируемой MMCSS для фоновых задач. Значение может влиять на звук/мультимедиа.", "HKLM", mm, "SystemResponsiveness", "10", risk: "Средний");
        Add("CPU / планировщик", "MMCSS network throttling", "Отключает сетевое ограничение MMCSS; эффект зависит от драйверов и нагрузки.", "HKLM", mm, "NetworkThrottlingIndex", "ffffffff", RegistryValueKind.DWord, "Средний");
        Add("CPU / планировщик", "Games GPU priority", "Приоритет GPU для профиля задач Games.", "HKLM", mm + "\\Tasks\\Games", "GPU Priority", "8", risk: "Средний");
        Add("CPU / планировщик", "Games CPU priority", "Приоритет CPU для профиля задач Games.", "HKLM", mm + "\\Tasks\\Games", "Priority", "6", risk: "Средний");
        Add("CPU / планировщик", "Games scheduling category", "Категория планирования мультимедийных задач.", "HKLM", mm + "\\Tasks\\Games", "Scheduling Category", "High", RegistryValueKind.String, "Средний");
        Add("CPU / планировщик", "Games SFIO priority", "Приоритет операций ввода-вывода для задач Games.", "HKLM", mm + "\\Tasks\\Games", "SFIO Priority", "High", RegistryValueKind.String, "Средний");
        Add("CPU / планировщик", "Power throttling", "Отключает механизм Power Throttling для приложений.", "HKLM", "SYSTEM\\CurrentControlSet\\Control\\Power\\PowerThrottling", "PowerThrottlingOff", "1", risk: "Средний");
        Add("CPU / планировщик", "Foreground lock timeout", "Настраивает задержку блокировки переключения окон.", "HKCU", "Control Panel\\Desktop", "ForegroundLockTimeout", "0");
        Add("CPU / планировщик", "Foreground flash count", "Число миганий окна при запросе внимания.", "HKCU", "Control Panel\\Desktop", "ForegroundFlashCount", "3");

        Add("Интерфейс Windows", "Menu show delay", "Убирает задержку открытия меню.", "HKCU", desk, "MenuShowDelay", "0", RegistryValueKind.String);
        Add("Интерфейс Windows", "Minimize animation", "Отключает анимацию сворачивания окон.", "HKCU", desk, "MinAnimate", "0", RegistryValueKind.String);
        Add("Интерфейс Windows", "Taskbar animations", "Отключает анимации панели задач.", "HKCU", exp, "TaskbarAnimations", "0");
        Add("Интерфейс Windows", "List view alpha select", "Отключает прозрачную рамку выделения.", "HKCU", exp, "ListviewAlphaSelect", "0");
        Add("Интерфейс Windows", "List view shadow", "Отключает тень под значками.", "HKCU", exp, "ListviewShadow", "0");
        Add("Интерфейс Windows", "Icons only on taskbar", "Управляет отображением подписей кнопок панели задач.", "HKCU", exp, "TaskbarGlomLevel", "0");
        Add("Интерфейс Windows", "Show file extensions", "Показывает расширения файлов в Проводнике.", "HKCU", exp, "HideFileExt", "0");
        Add("Интерфейс Windows", "Show hidden files", "Показывает скрытые файлы.", "HKCU", exp, "Hidden", "1");
        Add("Интерфейс Windows", "Hide protected OS files", "Оставляет защищённые системные файлы скрытыми.", "HKCU", exp, "ShowSuperHidden", "0");
        Add("Интерфейс Windows", "Launch folder windows separately", "Открывает папки в отдельном процессе.", "HKCU", exp, "SeparateProcess", "1");
        Add("Интерфейс Windows", "Disable thumbnail cache cleanup", "Сохраняет кэш эскизов между сеансами.", "HKCU", exp, "DisableThumbnailCache", "1");
        Add("Интерфейс Windows", "Show sync provider notifications", "Отключает рекламные уведомления синхронизации в Проводнике.", "HKCU", exp, "ShowSyncProviderNotifications", "0");
        Add("Интерфейс Windows", "Taskbar badges", "Отключает счётчики уведомлений на значках.", "HKCU", exp, "TaskbarBadges", "0");
        Add("Интерфейс Windows", "Taskbar small icons", "Использует компактные значки там, где поддерживается.", "HKCU", exp, "TaskbarSmallIcons", "1");
        Add("Интерфейс Windows", "Show recent files", "Отключает список недавних файлов в быстрых ссылках.", "HKCU", exp, "ShowRecent", "0");
        Add("Интерфейс Windows", "Show frequent folders", "Отключает список часто используемых папок.", "HKCU", exp, "ShowFrequent", "0");

        Add("Мышь и ввод", "Mouse acceleration", "Отключает системное ускорение мыши.", "HKCU", "Control Panel\\Mouse", "MouseSpeed", "0", RegistryValueKind.String);
        Add("Мышь и ввод", "Mouse threshold 1", "Отключает первый порог ускорения мыши.", "HKCU", "Control Panel\\Mouse", "MouseThreshold1", "0", RegistryValueKind.String);
        Add("Мышь и ввод", "Mouse threshold 2", "Отключает второй порог ускорения мыши.", "HKCU", "Control Panel\\Mouse", "MouseThreshold2", "0", RegistryValueKind.String);
        Add("Мышь и ввод", "Keyboard delay", "Устанавливает минимальную задержку повтора клавиатуры.", "HKCU", "Control Panel\\Keyboard", "KeyboardDelay", "0", RegistryValueKind.String);
        Add("Мышь и ввод", "Keyboard speed", "Устанавливает максимальную скорость повтора клавиатуры.", "HKCU", "Control Panel\\Keyboard", "KeyboardSpeed", "31", RegistryValueKind.String);

        Add("Конфиденциальность / фон", "Background apps global", "Отключает фоновую активность UWP-приложений. Может повлиять на уведомления.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\BackgroundAccessApplications", "GlobalUserDisabled", "1", risk: "Средний");
        Add("Конфиденциальность / фон", "Tailored experiences", "Отключает персонализированные советы и рекламу.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", "0");
        Add("Конфиденциальность / фон", "Advertising ID", "Отключает рекламный идентификатор Windows.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\AdvertisingInfo", "Enabled", "0");
        Add("Конфиденциальность / фон", "Suggested content", "Отключает предлагаемый контент в Settings.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "SubscribedContent-338389Enabled", "0");
        Add("Конфиденциальность / фон", "Consumer features", "Отключает автоматические предложения потребительских приложений.", "HKLM", "SOFTWARE\\Policies\\Microsoft\\Windows\\CloudContent", "DisableWindowsConsumerFeatures", "1");
        Add("Конфиденциальность / фон", "Windows tips", "Отключает советы Windows.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "SoftLandingEnabled", "0");
        Add("Конфиденциальность / фон", "Silent app install", "Отключает автоматические предложения установки приложений.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "SilentInstalledAppsEnabled", "0");
        Add("Конфиденциальность / фон", "Preinstalled app suggestions", "Отключает рекомендации предустановленных приложений.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "PreInstalledAppsEnabled", "0");
        Add("Конфиденциальность / фон", "System pane suggestions", "Отключает советы в меню Пуск.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "SystemPaneSuggestionsEnabled", "0");
        Add("Конфиденциальность / фон", "Subscribed content 310093", "Отключает один из каналов рекламного контента.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "SubscribedContent-310093Enabled", "0");
        Add("Конфиденциальность / фон", "Subscribed content 338388", "Отключает один из каналов рекомендаций.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "SubscribedContent-338388Enabled", "0");
        Add("Конфиденциальность / фон", "Subscribed content 338389", "Отключает один из каналов рекомендаций.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "SubscribedContent-338389Enabled", "0");
        Add("Конфиденциальность / фон", "Subscribed content 338393", "Отключает один из каналов рекомендаций.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "SubscribedContent-338393Enabled", "0");
        Add("Конфиденциальность / фон", "Subscribed content 353694", "Отключает рекламные подсказки на экране блокировки.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\ContentDeliveryManager", "SubscribedContent-353694Enabled", "0");

        Add("Обновления / доставка", "Delivery Optimization mode", "Ограничивает P2P-раздачу обновлений Windows.", "HKLM", "SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\DeliveryOptimization\\Config", "DODownloadMode", "0", risk: "Средний");
        Add("Обновления / доставка", "Delivery Optimization policy", "Запрещает загрузку обновлений с других ПК.", "HKLM", "SOFTWARE\\Policies\\Microsoft\\Windows\\DeliveryOptimization", "DODownloadMode", "0", risk: "Средний");
        Add("Обновления / доставка", "Disable update restart notifications", "Отключает часть уведомлений о перезапуске после обновлений.", "HKLM", "SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate", "SetUpdateNotificationLevel", "1", risk: "Средний");
        Add("Обновления / доставка", "Disable update toast", "Отключает всплывающие уведомления Windows Update.", "HKLM", "SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate", "SetUpdateNotificationLevel", "1", risk: "Средний");

        Add("Поиск / оболочка", "Disable search highlights", "Отключает выделения и рекомендации в поиске.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\SearchSettings", "IsDynamicSearchBoxEnabled", "0");
        Add("Поиск / оболочка", "Widgets policy", "Отключает панель виджетов политикой пользователя.", "HKLM", "SOFTWARE\\Policies\\Microsoft\\Dsh", "AllowNewsAndInterests", "0", risk: "Средний");
        Add("Поиск / оболочка", "Chat icon", "Скрывает кнопку Chat/Teams на панели задач.", "HKCU", exp, "TaskbarMn", "0");
        Add("Поиск / оболочка", "Widgets icon", "Скрывает кнопку Widgets на панели задач.", "HKCU", exp, "TaskbarDa", "0");
        Add("Поиск / оболочка", "Meet Now icon", "Скрывает кнопку Meet Now.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Policies\\Explorer", "HideSCAMeetNow", "1");

        Add("Система", "Visual effects preset", "Выбирает пресет производительности визуальных эффектов.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\VisualEffects", "VisualFXSetting", "2");
        Add("Система", "App launch tracking", "Отключает отслеживание запуска приложений для рекомендаций.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced", "Start_TrackProgs", "0");
        Add("Система", "Recent docs tracking", "Отключает отслеживание недавно открытых документов.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Advanced", "Start_TrackDocs", "0");
        Add("Система", "Auto end tasks", "Автоматически завершает зависшие приложения при выходе из системы; может привести к потере несохранённых данных.", "HKCU", desk, "AutoEndTasks", "1", RegistryValueKind.String, "Средний");
        Add("Система", "Hung app timeout", "Уменьшает ожидание ответа зависшего приложения.", "HKCU", desk, "HungAppTimeout", "5000", RegistryValueKind.String, "Средний");
        Add("Система", "Wait to kill app timeout", "Уменьшает ожидание завершения приложения при выключении.", "HKCU", desk, "WaitToKillAppTimeout", "5000", RegistryValueKind.String, "Средний");
        Add("Система", "Explorer startup delay", "Убирает искусственную задержку запуска приложений автозагрузки.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Serialize", "StartupDelayInMSec", "0", RegistryValueKind.DWord, "Средний");
        Add("Система", "Aero Peek", "Отключает предварительный просмотр рабочего стола при наведении на кнопку показа рабочего стола.", "HKCU", "Software\\Microsoft\\Windows\\DWM", "EnableAeroPeek", "0", RegistryValueKind.DWord, "Низкий");

        Add("Система", "Disable transparency effects", "Отключает эффекты прозрачности интерфейса Windows.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize", "EnableTransparency", "0");

        if (x.Count != 74)
            throw new InvalidOperationException($"Catalog must contain 74 entries; found {x.Count}.");

        return x;
    }

    private RegistryKey Base(string hive) =>
        RegistryKey.OpenBaseKey(
            hive == "HKLM" ? RegistryHive.LocalMachine : RegistryHive.CurrentUser,
            RegistryView.Registry64);

    private Backup Capture(Setting s)
    {
        using var b = Base(s.Hive);
        using var k = b.OpenSubKey(s.Key, false);

        bool exists = k?.GetValueNames().Contains(
            s.ValueName,
            StringComparer.OrdinalIgnoreCase) == true;

        object? val = exists
            ? k!.GetValue(s.ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)
            : null;

        var kind = exists ? k!.GetValueKind(s.ValueName) : s.Kind;

        return new Backup
        {
            Id = s.Id,
            Hive = s.Hive,
            Key = s.Key,
            ValueName = s.ValueName,
            Existed = exists,
            Kind = kind.ToString(),
            Value = exists ? SerializeValue(val, kind) : null,
            SavedAt = DateTime.UtcNow
        };
    }

    private static string? SerializeValue(object? v, RegistryValueKind k) =>
        v == null ? null : k switch
        {
            RegistryValueKind.Binary => Convert.ToBase64String((byte[])v),
            RegistryValueKind.MultiString => JsonSerializer.Serialize((string[])v),
            _ => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)
        };

    private static object ParseValue(string? v, RegistryValueKind k) =>
        k switch
        {
            RegistryValueKind.DWord => Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture),
            RegistryValueKind.QWord => Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture),
            RegistryValueKind.Binary => Convert.FromBase64String(v ?? ""),
            RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(v ?? "[]") ?? Array.Empty<string>(),
            _ => v ?? ""
        };

    private void SaveBackups()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_backupFile)!);

        File.WriteAllText(
            _backupFile,
            JsonSerializer.Serialize(_backups, new JsonSerializerOptions
            {
                WriteIndented = true
            }));
    }

    private void LoadBackups()
    {
        try
        {
            if (File.Exists(_backupFile))
            {
                _backups = JsonSerializer.Deserialize<List<Backup>>(
                    File.ReadAllText(_backupFile)) ?? new();
            }
        }
        catch (Exception e)
        {
            Log("Не удалось прочитать backup: " + e.Message);
        }
    }

    private Backup? GetBackup(int id) =>
        _backups.LastOrDefault(b => b.Id == id);

    private void Apply(Setting s)
    {
        var backup = GetBackup(s.Id);

        if (backup == null)
        {
            backup = Capture(s);
            _backups.Add(backup);
            SaveBackups();
        }

        using var b = Base(s.Hive);

        using var k = b.CreateSubKey(s.Key, true)
            ?? throw new InvalidOperationException("Не удалось открыть ключ реестра.");

        object value = s.Kind switch
        {
            RegistryValueKind.DWord =>
                s.Target.Equals("ffffffff", StringComparison.OrdinalIgnoreCase)
                    ? unchecked((int)0xffffffff)
                    : Convert.ToInt32(s.Target, System.Globalization.CultureInfo.InvariantCulture),

            RegistryValueKind.QWord =>
                Convert.ToInt64(s.Target, System.Globalization.CultureInfo.InvariantCulture),

            _ => s.Target
        };

        k.SetValue(s.ValueName, value, s.Kind);

        s.Status = "Применено";

        Log($"Применено: {s.Name} → {s.Target}");

        RefreshDetail();
    }

    private void Rollback(Setting s)
    {
        var backup = GetBackup(s.Id);

        if (backup == null)
        {
            Log($"Нет сохранённого исходного значения: {s.Name}");
            return;
        }

        using var b = Base(backup.Hive);
        using var k = b.OpenSubKey(backup.Key, true);

        if (backup.Existed)
        {
            using var writable = k ?? b.CreateSubKey(backup.Key, true)!;

            var kind = Enum.Parse<RegistryValueKind>(backup.Kind);

            writable.SetValue(
                backup.ValueName,
                ParseValue(backup.Value, kind),
                kind);

            s.Status = "Восстановлено";
        }
        else
        {
            k?.DeleteValue(backup.ValueName, false);
            s.Status = "Удалено (исходно отсутствовало)";
        }

        Log($"Откат: {s.Name}");

        _backups.RemoveAll(z => z.Id == s.Id);

        SaveBackups();

        RefreshDetail();
    }

    private string ReadCurrent(Setting s)
    {
        try
        {
            using var b = Base(s.Hive);
            using var k = b.OpenSubKey(s.Key, false);

            if (k == null ||
                !k.GetValueNames().Contains(
                    s.ValueName,
                    StringComparer.OrdinalIgnoreCase))
            {
                return "(значение отсутствует)";
            }

            var v = k.GetValue(
                s.ValueName,
                null,
                RegistryValueOptions.DoNotExpandEnvironmentNames);

            return SerializeValue(v, k.GetValueKind(s.ValueName)) ?? "(пусто)";
        }
        catch (Exception e)
        {
            return "Ошибка чтения: " + e.Message;
        }
    }

    private void RefreshAll()
    {
        foreach (var s in _all)
        {
            var cur = ReadCurrent(s);

            s.Status = cur == s.Target
                ? "Уже задано"
                : GetBackup(s.Id) != null
                    ? "Есть backup"
                    : "Не применено";
        }

        SettingsGrid.Items.Refresh();

        RefreshDetail();

        FooterStatus.Text =
            $"{_all.Count} функций · {_backups.Count} исходных значений сохранено";
    }

    private void RefreshDetail()
    {
        if (_selected == null)
            return;

        DetailName.Text = $"{_selected.Id:00}. {_selected.Name}";
        DetailDescription.Text = _selected.Description;
        DetailRisk.Text = _selected.Risk;
        DetailPath.Text = _selected.FullPath + "  [" + _selected.Kind + "]";
        DetailCurrent.Text = ReadCurrent(_selected);
        DetailTarget.Text = _selected.Target;

        var b = GetBackup(_selected.Id);

        DetailOriginal.Text = b == null
            ? "Не сохранено (будет сохранено перед первым применением)"
            : b.Existed
                ? $"{b.Value} ({b.Kind})"
                : "(значение отсутствовало)";
    }

    private void Log(string message)
    {
        if (LogBox == null)
            return;

        LogBox.AppendText(
            $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");

        LogBox.ScrollToEnd();
    }

    private void Setting_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing)
            return;

        _selected = SettingsGrid.SelectedItem as Setting;

        RefreshDetail();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshAll();
        Log("Проверка завершена.");
    }

    private void RefreshDetail_Click(object sender, RoutedEventArgs e) =>
        RefreshDetail();

    private void ApplyOne_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null)
            return;

        try
        {
            Apply(_selected);
            RefreshAll();
        }
        catch (Exception ex)
        {
            Log("ОШИБКА применения " + _selected.Name + ": " + ex.Message);

            MessageBox.Show(
                ex.Message,
                "OptiPanel",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void RollbackOne_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null)
            return;

        try
        {
            Rollback(_selected);
            RefreshAll();
        }
        catch (Exception ex)
        {
            Log("ОШИБКА отката: " + ex.Message);

            MessageBox.Show(
                ex.Message,
                "OptiPanel",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void RollbackAll_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
            "Восстановить исходные значения всех параметров, для которых есть backup?",
            "Подтверждение",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        foreach (var s in _all.ToList())
        {
            try
            {
                if (GetBackup(s.Id) != null)
                    Rollback(s);
            }
            catch (Exception ex)
            {
                Log($"ОШИБКА отката {s.Name}: {ex.Message}");
            }
        }

        RefreshAll();
    }

    private void ApplyProfile_Click(object sender, RoutedEventArgs e)
    {
        var candidates = _all
            .Where(s => s.Category is
                "Игры" or
                "CPU / планировщик" or
                "Мышь и ввод" or
                "Интерфейс Windows" or
                "Система")
            .Where(s => s.Risk == "Низкий")
            .ToList();

        var answer = MessageBox.Show(
            $"Применить {candidates.Count} низкорисковых настроек профиля CS2? Средний риск и политики не включены. Будут сохранены исходные значения.",
            "CS2 Competitive",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
            return;

        foreach (var s in candidates)
        {
            try
            {
                Apply(s);
            }
            catch (Exception ex)
            {
                Log($"Пропуск {s.Name}: {ex.Message}");
            }
        }

        RefreshAll();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        Filter();
    }

    private void Category_Changed(object sender, SelectionChangedEventArgs e)
    {
        Filter();
    }

    private void Filter()
    {
        // Не запускаем фильтр до завершения инициализации окна.
        if (_isInitializing ||
            SettingsGrid == null ||
            CategoryBox == null ||
            SearchBox == null ||
            SettingsGrid.ItemsSource == null)
        {
            return;
        }

        string q = SearchBox.Text?.Trim() ?? "";
        string cat = CategoryBox.SelectedItem?.ToString() ?? "Все разделы";

        var view = CollectionViewSource.GetDefaultView(SettingsGrid.ItemsSource);

        if (view == null)
            return;

        view.Filter = item =>
        {
            if (item is not Setting s)
                return false;

            bool categoryMatches =
                cat == "Все разделы" || s.Category == cat;

            bool searchMatches =
                q.Length == 0 ||
                s.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                s.Description.Contains(q, StringComparison.OrdinalIgnoreCase);

            return categoryMatches && searchMatches;
        };
    }
}
