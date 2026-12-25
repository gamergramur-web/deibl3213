
using Microsoft.Win32;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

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

    public sealed class ProcessRow
    {
        public string Name { get; set; } = "";
        public int Pid { get; set; }
        public double MemoryMb { get; set; }
        public string CpuTime { get; set; } = "";
    }

    public sealed class StartupRow
    {
        public string Name { get; set; } = "";
        public string Command { get; set; } = "";
        public string Location { get; set; } = "";
    }

    private sealed class PowerPlanItem(string guid, string name)
    {
        public string Guid { get; } = guid;
        public string Name { get; } = name;
        public override string ToString() => Name;
    }

    private readonly List<Setting> _all = BuildCatalog();
    private List<Backup> _backups = new();
    private Setting? _selected;
    private bool _isInitializing = true;

    private readonly string _backupFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "OptiPanel", "backups.json");

    private readonly DispatcherTimer _monitorTimer =
        new() { Interval = TimeSpan.FromSeconds(1) };

    private readonly DispatcherTimer _priorityResetTimer =
        new() { Interval = TimeSpan.FromSeconds(60) };

    private int _priorityTestPid = -1;
    private ProcessPriorityClass? _originalPriority;

    private ulong _lastIdle, _lastKernel, _lastUser;
    private bool _hasCpuSample;

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys;
        public ulong ullTotalPageFile, ullAvailPageFile;
        public ulong ullTotalVirtual, ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(
        out FILETIME idle, out FILETIME kernel, out FILETIME user);

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint Low;
        public uint High;
        public ulong Value => ((ulong)High << 32) | Low;
    }

    public MainWindow()
    {
        InitializeComponent();

        SettingsGrid.ItemsSource = _all;
        LoadBackups();

        CategoryBox.Items.Add("Все разделы");
        foreach (var category in _all.Select(s => s.Category).Distinct())
            CategoryBox.Items.Add(category);

        CategoryBox.SelectedIndex = 0;
        _isInitializing = false;

        Filter();
        RefreshAll();
        LoadPowerPlans();
        MonitorRefresh();

        _monitorTimer.Tick += (_, _) => MonitorRefresh();
        _monitorTimer.Start();

        _priorityResetTimer.Tick += (_, _) => RestoreCs2Priority();
        
        Log("OptiPanel запущен. Резервное копирование включено.");

        if (!IsAdministrator())
            Log("Без прав администратора некоторые системные изменения недоступны.");
    }

    private static bool IsAdministrator()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(
            WindowsBuiltInRole.Administrator);
    }

    private static List<Setting> BuildCatalog()
    {
        var x = new List<Setting>();
        int n = 0;

        void Add(string cat, string name, string desc,
            string hive, string key, string value, string target,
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

        Add("CPU / планировщик", "MMCSS system responsiveness", "Настройка доли CPU, резервируемой MMCSS для фоновых задач. Может влиять на звук.", "HKLM", mm, "SystemResponsiveness", "10", risk: "Средний");
        Add("CPU / планировщик", "MMCSS network throttling", "Отключает сетевое ограничение MMCSS; эффект зависит от драйверов.", "HKLM", mm, "NetworkThrottlingIndex", "ffffffff", RegistryValueKind.DWord, "Средний");
        Add("CPU / планировщик", "Games GPU priority", "Приоритет GPU для профиля задач Games.", "HKLM", mm + "\\Tasks\\Games", "GPU Priority", "8", risk: "Средний");
        Add("CPU / планировщик", "Games CPU priority", "Приоритет CPU для профиля задач Games.", "HKLM", mm + "\\Tasks\\Games", "Priority", "6", risk: "Средний");
        Add("CPU / планировщик", "Games scheduling category", "Категория планирования мультимедийных задач.", "HKLM", mm + "\\Tasks\\Games", "Scheduling Category", "High", RegistryValueKind.String, "Средний");
        Add("CPU / планировщик", "Games SFIO priority", "Приоритет операций ввода-вывода для задач Games.", "HKLM", mm + "\\Tasks\\Games", "SFIO Priority", "High", RegistryValueKind.String, "Средний");
        Add("CPU / планировщик", "Power throttling", "Отключает механизм Power Throttling для приложений.", "HKLM", "SYSTEM\\CurrentControlSet\\Control\\Power\\PowerThrottling", "PowerThrottlingOff", "1", risk: "Средний");
        Add("CPU / планировщик", "Foreground lock timeout", "Настраивает задержку блокировки переключения окон.", "HKCU", desk, "ForegroundLockTimeout", "0");
        Add("CPU / планировщик", "Foreground flash count", "Число миганий окна при запросе внимания.", "HKCU", desk, "ForegroundFlashCount", "3");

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
        Add("Интерфейс Windows", "Show sync provider notifications", "Отключает уведомления синхронизации в Проводнике.", "HKCU", exp, "ShowSyncProviderNotifications", "0");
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
        Add("Обновления / доставка", "Disable update toast", "Дублирующая запись того же параметра Windows Update; оставлена для совместимости каталога.", "HKLM", "SOFTWARE\\Policies\\Microsoft\\Windows\\WindowsUpdate", "SetUpdateNotificationLevel", "1", risk: "Средний");

        Add("Поиск / оболочка", "Disable search highlights", "Отключает выделения и рекомендации в поиске.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\SearchSettings", "IsDynamicSearchBoxEnabled", "0");
        Add("Поиск / оболочка", "Widgets policy", "Отключает панель виджетов политикой пользователя.", "HKLM", "SOFTWARE\\Policies\\Microsoft\\Dsh", "AllowNewsAndInterests", "0", risk: "Средний");
        Add("Поиск / оболочка", "Chat icon", "Скрывает кнопку Chat/Teams на панели задач.", "HKCU", exp, "TaskbarMn", "0");
        Add("Поиск / оболочка", "Widgets icon", "Скрывает кнопку Widgets на панели задач.", "HKCU", exp, "TaskbarDa", "0");
        Add("Поиск / оболочка", "Meet Now icon", "Скрывает кнопку Meet Now.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Policies\\Explorer", "HideSCAMeetNow", "1");

        Add("Система", "Visual effects preset", "Выбирает пресет производительности визуальных эффектов.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\VisualEffects", "VisualFXSetting", "2");
        Add("Система", "App launch tracking", "Отключает отслеживание запуска приложений для рекомендаций.", "HKCU", exp, "Start_TrackProgs", "0");
        Add("Система", "Recent docs tracking", "Отключает отслеживание недавно открытых документов.", "HKCU", exp, "Start_TrackDocs", "0");
        Add("Система", "Auto end tasks", "Автоматически завершает зависшие приложения при выходе; возможна потеря несохранённых данных.", "HKCU", desk, "AutoEndTasks", "1", RegistryValueKind.String, "Средний");
        Add("Система", "Hung app timeout", "Уменьшает ожидание ответа зависшего приложения.", "HKCU", desk, "HungAppTimeout", "5000", RegistryValueKind.String, "Средний");
        Add("Система", "Wait to kill app timeout", "Уменьшает ожидание завершения приложения при выключении.", "HKCU", desk, "WaitToKillAppTimeout", "5000", RegistryValueKind.String, "Средний");
        Add("Система", "Explorer startup delay", "Убирает искусственную задержку запуска приложений автозагрузки.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\Serialize", "StartupDelayInMSec", "0");
        Add("Система", "Aero Peek", "Отключает предварительный просмотр рабочего стола при наведении.", "HKCU", "Software\\Microsoft\\Windows\\DWM", "EnableAeroPeek", "0");
        Add("Система", "Disable transparency effects", "Отключает эффекты прозрачности интерфейса Windows.", "HKCU", "Software\\Microsoft\\Windows\\CurrentVersion\\Themes\\Personalize", "EnableTransparency", "0");

        if (x.Count != 74)
            throw new InvalidOperationException(
                $"Каталог должен содержать 74 записи; найдено {x.Count}.");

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
            s.ValueName, StringComparer.OrdinalIgnoreCase) == true;

        object? val = exists
            ? k!.GetValue(s.ValueName, null,
                RegistryValueOptions.DoNotExpandEnvironmentNames)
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
            _ => Convert.ToString(v, CultureInfo.InvariantCulture)
        };

    private static object ParseValue(string? v, RegistryValueKind k) =>
        k switch
        {
            RegistryValueKind.DWord => Convert.ToInt32(v, CultureInfo.InvariantCulture),
            RegistryValueKind.QWord => Convert.ToInt64(v, CultureInfo.InvariantCulture),
            RegistryValueKind.Binary => Convert.FromBase64String(v ?? ""),
            RegistryValueKind.MultiString =>
                JsonSerializer.Deserialize<string[]>(v ?? "[]") ?? Array.Empty<string>(),
            _ => v ?? ""
        };

    private void SaveBackups()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_backupFile)!);
        File.WriteAllText(_backupFile,
            JsonSerializer.Serialize(_backups,
                new JsonSerializerOptions { WriteIndented = true }));
    }

    private void LoadBackups()
    {
        try
        {
            if (File.Exists(_backupFile))
                _backups = JsonSerializer.Deserialize<List<Backup>>(
                    File.ReadAllText(_backupFile)) ?? new();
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
        var samePath = _backups.LastOrDefault(b =>
            b.Hive == s.Hive &&
            b.Key.Equals(s.Key, StringComparison.OrdinalIgnoreCase) &&
            b.ValueName.Equals(s.ValueName, StringComparison.OrdinalIgnoreCase));

        if (GetBackup(s.Id) == null)
        {
            var backup = samePath == null
                ? Capture(s)
                : new Backup
                {
                    Id = s.Id,
                    Hive = samePath.Hive,
                    Key = samePath.Key,
                    ValueName = samePath.ValueName,
                    Existed = samePath.Existed,
                    Kind = samePath.Kind,
                    Value = samePath.Value,
                    SavedAt = samePath.SavedAt
                };

            backup.Id = s.Id;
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
                    : Convert.ToInt32(s.Target, CultureInfo.InvariantCulture),
            RegistryValueKind.QWord =>
                Convert.ToInt64(s.Target, CultureInfo.InvariantCulture),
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
            writable.SetValue(backup.ValueName,
                ParseValue(backup.Value, kind), kind);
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
                    s.ValueName, StringComparer.OrdinalIgnoreCase))
                return "(значение отсутствует)";

            var v = k.GetValue(s.ValueName, null,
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
            string cur = ReadCurrent(s);
            s.Status = cur == s.Target
                ? "Уже задано"
                : GetBackup(s.Id) != null
                    ? "Есть backup"
                    : "Не применено";
        }

        SettingsGrid.Items.Refresh();
        RefreshDetail();

        FooterStatus.Text =
            $"{_all.Count} параметра · {_backups.Count} резервных копий";
    }

    private void RefreshDetail()
    {
        if (_selected == null) return;

        DetailName.Text = $"{_selected.Id:00}. {_selected.Name}";
        DetailDescription.Text = _selected.Description;
        DetailRisk.Text = _selected.Risk;
        DetailPath.Text = _selected.FullPath + " [" + _selected.Kind + "]";
        DetailCurrent.Text = ReadCurrent(_selected);
        DetailTarget.Text = _selected.Target;

        var b = GetBackup(_selected.Id);

        DetailOriginal.Text = b == null
            ? "Не сохранено (сохранится перед первым применением)"
            : b.Existed
                ? $"{b.Value} ({b.Kind})"
                : "(значение отсутствовало)";
    }

    private void Log(string message)
    {
        if (LogBox == null) return;

        LogBox.AppendText(
            $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");

        LogBox.ScrollToEnd();
    }

    private void Setting_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        _selected = SettingsGrid.SelectedItem as Setting;
        RefreshDetail();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e)
    {
        RefreshAll();
        MonitorRefresh();
        Log("Проверка завершена.");
    }

    private void RefreshDetail_Click(object sender, RoutedEventArgs e) =>
        RefreshDetail();

    private void ApplyOne_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;

        try
        {
            Apply(_selected);
            RefreshAll();
        }
        catch (Exception ex)
        {
            Log("ОШИБКА применения " + _selected.Name + ": " + ex.Message);
            MessageBox.Show(ex.Message, "OptiPanel",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RollbackOne_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;

        try
        {
            Rollback(_selected);
            RefreshAll();
        }
        catch (Exception ex)
        {
            Log("ОШИБКА отката: " + ex.Message);
            MessageBox.Show(ex.Message, "OptiPanel",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RollbackAll_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
            "Восстановить исходные значения всех параметров, для которых есть backup?",
            "Подтверждение",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;

        foreach (var s in _all.AsEnumerable().Reverse().ToList())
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
            .Where(s => s.Category is "Игры" or "Мышь и ввод" or "Интерфейс Windows")
            .Where(s => s.Risk == "Низкий")
            .ToList();

        if (MessageBox.Show(
            $"Применить {candidates.Count} низкорисковых настроек? Это не гарантирует прирост FPS. Исходные значения будут сохранены.",
            "CS2 Competitive",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        foreach (var s in candidates)
        {
            try { Apply(s); }
            catch (Exception ex) { Log($"Пропуск {s.Name}: {ex.Message}"); }
        }

        RefreshAll();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => Filter();
    private void Category_Changed(object sender, SelectionChangedEventArgs e) => Filter();

    private void Filter()
    {
        if (_isInitializing ||
            SettingsGrid == null ||
            CategoryBox == null ||
            SearchBox == null ||
            SettingsGrid.ItemsSource == null)
            return;

        string q = SearchBox.Text?.Trim() ?? "";
        string cat = CategoryBox.SelectedItem?.ToString() ?? "Все разделы";

        var view = CollectionViewSource.GetDefaultView(SettingsGrid.ItemsSource);
        if (view == null) return;

        view.Filter = item =>
            item is Setting s &&
            (cat == "Все разделы" || s.Category == cat) &&
            (q.Length == 0 ||
             s.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
             s.Description.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    private void MonitorRefresh_Click(object sender, RoutedEventArgs e) =>
        MonitorRefresh();

    private void MonitorRefresh()
    {
        try
        {
            using var cs = Process.GetProcessesByName("cs2").FirstOrDefault();

            Cs2Status.Text = cs == null ? "Не запущена" : "ЗАПУЩЕНА";
            Cs2Pid.Text = cs == null ? "Процесс не найден" : $"PID: {cs.Id}";

            if (GetSystemTimes(out var idle, out var kernel, out var user))
            {
                ulong i = idle.Value, k = kernel.Value, u = user.Value;

                if (_hasCpuSample)
                {
                    ulong total = (k - _lastKernel) + (u - _lastUser);
                    ulong idleDelta = i - _lastIdle;

                    double pct = total == 0
                        ? 0
                        : Math.Clamp(100.0 * (total - idleDelta) / total, 0, 100);

                    CpuValue.Text = $"{pct:0}%";
                }

                _lastIdle = i;
                _lastKernel = k;
                _lastUser = u;
                _hasCpuSample = true;
            }

            var mem = new MEMORYSTATUSEX
            {
                dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
            };

            if (GlobalMemoryStatusEx(ref mem))
            {
                double used = (mem.ullTotalPhys - mem.ullAvailPhys) / 1024d / 1024d / 1024d;
                double total = mem.ullTotalPhys / 1024d / 1024d / 1024d;

                RamValue.Text = $"{used:0.0} / {total:0.0} ГБ";
                RamDetail.Text = $"Занято {mem.dwMemoryLoad}%";
            }

            var rows = new List<ProcessRow>();

            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    rows.Add(new ProcessRow
                    {
                        Name = p.ProcessName,
                        Pid = p.Id,
                        MemoryMb = Math.Round(p.WorkingSet64 / 1024d / 1024d, 1),
                        CpuTime = p.TotalProcessorTime.ToString(@"mm\:ss")
                    });
                }
                catch { }
                finally { p.Dispose(); }
            }

            ProcessesGrid.ItemsSource = rows
                .OrderByDescending(p => p.MemoryMb)
                .Take(30)
                .ToList();
        }
        catch (Exception ex)
        {
            Log("Мониторинг: " + ex.Message);
        }
    }

    private void LoadPowerPlans()
    {
        try
        {
            string output = RunPowerCfg("/list");
            var plans = Regex.Matches(output, @"([0-9a-fA-F-]{36}).*?\((.*?)\)");

            PowerPlanBox.Items.Clear();

            foreach (Match m in plans)
                PowerPlanBox.Items.Add(
                    new PowerPlanItem(m.Groups[1].Value, m.Groups[2].Value));

            string active = Regex.Match(output, @"([0-9a-fA-F-]{36})\s+\*")
                .Groups[1].Value;

            for (int i = 0; i < PowerPlanBox.Items.Count; i++)
            {
                if (PowerPlanBox.Items[i] is PowerPlanItem p &&
                    p.Guid.Equals(active, StringComparison.OrdinalIgnoreCase))
                    PowerPlanBox.SelectedIndex = i;
            }

            PowerPlanValue.Text =
                PowerPlanBox.SelectedItem is PowerPlanItem selected
                    ? selected.Name
                    : "Не определён";
        }
        catch (Exception ex)
        {
            PowerPlanValue.Text = "Недоступно";
            Log("Не удалось прочитать планы питания: " + ex.Message);
        }
    }

    private static string RunPowerCfg(string args)
    {
        using var p = Process.Start(new ProcessStartInfo(
            "powercfg.exe", args)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        }) ?? throw new InvalidOperationException("Не удалось запустить powercfg.");

        string output = p.StandardOutput.ReadToEnd();
        string error = p.StandardError.ReadToEnd();
        p.WaitForExit(5000);

        if (p.ExitCode != 0)
            throw new InvalidOperationException(error);

        return output;
    }

    private void ApplyPowerPlan_Click(object sender, RoutedEventArgs e)
    {
        if (PowerPlanBox.SelectedItem is not PowerPlanItem plan)
            return;

        try
        {
            RunPowerCfg("/setactive " + plan.Guid);
            PowerPlanValue.Text = plan.Name;
            Log("Выбран план питания: " + plan.Name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "OptiPanel",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenCs2Folder_Click(object sender, RoutedEventArgs e)
    {
        string[] paths =
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "Steam", "steamapps", "common", "Counter-Strike Global Offensive"),

            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "Steam", "steamapps", "common", "Counter-Strike Global Offensive")
        };

        string? path = paths.FirstOrDefault(Directory.Exists);

        if (path == null)
        {
            MessageBox.Show(
                "Стандартная папка CS2 не найдена. Проверь путь установки в Steam.",
                "OptiPanel");
            return;
        }

        Process.Start(new ProcessStartInfo("explorer.exe", path)
        {
            UseShellExecute = true
        });
    }

    private void ImportPresentMon_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Выбери CSV из PresentMon",
            Filter = "CSV (*.csv)|*.csv|Все файлы (*.*)|*.*"
        };

        if (dlg.ShowDialog() != true)
            return;

        try
        {
            var lines = File.ReadLines(dlg.FileName)
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .ToList();

            if (lines.Count < 3)
                throw new InvalidDataException("В CSV недостаточно строк.");

            var header = SplitCsv(lines[0]);

            int idx = Array.FindIndex(header, h =>
                h.Equals("MsBetweenPresents", StringComparison.OrdinalIgnoreCase) ||
                h.Equals("MsBetweenDisplayChange", StringComparison.OrdinalIgnoreCase) ||
                h.Equals("FrameTime", StringComparison.OrdinalIgnoreCase));

            if (idx < 0)
                throw new InvalidDataException(
                    "Не найден столбец frametime в CSV.");

            var values = new List<double>();

            foreach (var line in lines.Skip(1))
            {
                var cols = SplitCsv(line);

                if (idx < cols.Length &&
                    double.TryParse(cols[idx], NumberStyles.Float,
                        CultureInfo.InvariantCulture, out double ms) &&
                    ms > 0 && ms < 1000)
                {
                    values.Add(ms);
                }
            }

            if (values.Count < 100)
                throw new InvalidDataException(
                    "Найдено меньше 100 корректных кадров.");

            values.Sort();

            double avgMs = values.Average();
            double p99 = Percentile(values, .99);
            double avgFps = 1000 / avgMs;
            double p1 = 1000 / p99;

            OptAvg.Text = $"{avgFps:0.0}";
            OptP1.Text = $"{p1:0.0}";
            OptFrameTime.Text = $"{p99:0.000} мс";

            PresentMonResult.Text =
                $"Кадров: {values.Count:N0}\n" +
                $"AVG: {avgFps:0.0} FPS\n" +
                $"P1 (оценка через P99 frametime): {p1:0.0} FPS\n" +
                $"Средний frametime: {avgMs:0.000} мс\n" +
                $"P99 frametime: {p99:0.000} мс\n" +
                $"Файл: {Path.GetFileName(dlg.FileName)}";

            Log($"Импорт PresentMon: {avgFps:0.0} AVG / {p1:0.0} P1.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Ошибка CSV",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static double Percentile(List<double> sorted, double percentile)
    {
        int index = Math.Clamp(
            (int)Math.Ceiling(percentile * sorted.Count) - 1,
            0, sorted.Count - 1);

        return sorted[index];
    }

    private static string[] SplitCsv(string line)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        bool quoted = false;

        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];

            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (c == ',' && !quoted)
            {
                result.Add(sb.ToString().Trim());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        result.Add(sb.ToString().Trim());
        return result.ToArray();
    }

    private void RunOptimizationDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var sb = new StringBuilder();

        sb.AppendLine("OPTIPANEL DIAGNOSTICS");
        sb.AppendLine($"Время: {DateTime.Now}");
        sb.AppendLine(new string('-', 45));

        var mem = new MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
        };

        if (GlobalMemoryStatusEx(ref mem))
        {
            double used = (mem.ullTotalPhys - mem.ullAvailPhys) / 1024d / 1024d / 1024d;
            double total = mem.ullTotalPhys / 1024d / 1024d / 1024d;

            sb.AppendLine($"RAM: {used:0.00} / {total:0.00} GB");
            sb.AppendLine($"RAM usage: {mem.dwMemoryLoad}%");
        }

        using var cs = Process.GetProcessesByName("cs2").FirstOrDefault();

        if (cs != null)
        {
            sb.AppendLine();
            sb.AppendLine("CS2:");
            sb.AppendLine($"PID: {cs.Id}");
            sb.AppendLine($"Priority: {cs.PriorityClass}");
            sb.AppendLine($"Memory: {cs.WorkingSet64 / 1024d / 1024d:0.0} MB");
            sb.AppendLine($"Threads: {cs.Threads.Count}");
        }
        else
        {
            sb.AppendLine();
            sb.AppendLine("CS2 не запущена.");
        }

        sb.AppendLine();
        sb.AppendLine("TOP PROCESSES BY MEMORY:");

        var processes = new List<(string Name, double Memory)>();

        foreach (var p in Process.GetProcesses())
        {
            try
            {
                processes.Add((
                    p.ProcessName,
                    p.WorkingSet64 / 1024d / 1024d));
            }
            catch { }
            finally { p.Dispose(); }
        }

        foreach (var p in processes.OrderByDescending(x => x.Memory).Take(10))
            sb.AppendLine($"{p.Name}: {p.Memory:0.0} MB");

        OptimizationResult.Text = sb.ToString();

        PriorityResult.Text = cs == null
            ? "CS2 не запущена"
            : $"Текущий приоритет: {cs.PriorityClass}";
    }

    private void SetCs2AboveNormal_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var cs = Process.GetProcessesByName("cs2").FirstOrDefault();

            if (cs == null)
            {
                PriorityResult.Text = "CS2 не запущена.";
                return;
            }

            if (_priorityTestPid != -1)
                RestoreCs2Priority();

            _priorityTestPid = cs.Id;
            _originalPriority = cs.PriorityClass;

            cs.PriorityClass = ProcessPriorityClass.AboveNormal;

            _priorityResetTimer.Stop();
            _priorityResetTimer.Start();

            PriorityResult.Text =
                "Above Normal включён. Автовозврат через 60 секунд.";

            Log("Для CS2 установлен временный Above Normal.");
        }
        catch (Exception ex)
        {
            PriorityResult.Text = "Не удалось изменить приоритет: " + ex.Message;
        }
    }

    private void SetCs2Normal_Click(object sender, RoutedEventArgs e)
    {
        RestoreCs2Priority();
    }

    private void RestoreCs2Priority()
    {
        _priorityResetTimer.Stop();

        if (_priorityTestPid == -1 || _originalPriority == null)
        {
            PriorityResult.Text = "Обычный режим.";
            return;
        }

        try
        {
            using var process = Process.GetProcessById(_priorityTestPid);
            process.PriorityClass = _originalPriority.Value;

            PriorityResult.Text = "Исходный приоритет восстановлен.";
            Log("Исходный приоритет CS2 восстановлен.");
        }
        catch (ArgumentException)
        {
            PriorityResult.Text = "CS2 уже закрыта.";
        }
        catch (Exception ex)
        {
            PriorityResult.Text = "Не удалось восстановить приоритет: " + ex.Message;
        }
        finally
        {
            _priorityTestPid = -1;
            _originalPriority = null;
        }
    }

    private void ScanStartup_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = new List<StartupRow>();

            void ReadRunKey(RegistryKey root, string path, string location)
            {
                using var key = root.OpenSubKey(path, false);
                if (key == null) return;

                foreach (var name in key.GetValueNames())
                {
                    try
                    {
                        items.Add(new StartupRow
                        {
                            Name = name,
                            Command = Convert.ToString(key.GetValue(name)) ?? "",
                            Location = location
                        });
                    }
                    catch { }
                }
            }

            ReadRunKey(
                Registry.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                "HKCU");

            ReadRunKey(
                Registry.LocalMachine,
                @"Software\Microsoft\Windows\CurrentVersion\Run",
                "HKLM");

            ReadRunKey(
                Registry.LocalMachine,
                @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run",
                "HKLM x86");

            string startupFolder = Environment.GetFolderPath(
                Environment.SpecialFolder.Startup);

            if (Directory.Exists(startupFolder))
            {
                foreach (var file in Directory.GetFiles(startupFolder))
                {
                    items.Add(new StartupRow
                    {
                        Name = Path.GetFileName(file),
                        Command = file,
                        Location = "Startup"
                    });
                }
            }

            StartupGrid.ItemsSource = items;
            Log("Автозагрузка проверена. Записей: " + items.Count);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Ошибка проверки автозагрузки:\n" + ex.Message,
                "OptiPanel",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ScanOverlays_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string[] known = {
                "Discord",
                "NVIDIA Share",
                "NVIDIA Overlay",
                "GameBar",
                "GameBarFTServer",
                "Overwolf",
                "RTSS",
                "RivaTuner",
                "Steam"
            };

            var found = new List<string>();

            foreach (var process in Process.GetProcesses())
            {
                try
                {
                    string name = process.ProcessName;

                    if (known.Any(x =>
                        name.Contains(
                            x.Replace(" ", ""),
                            StringComparison.OrdinalIgnoreCase)))
                    {
                        found.Add($"{name} (PID {process.Id})");
                    }
                }
                catch { }
                finally
                {
                    process.Dispose();
                }
            }

            OverlayResult.Text = found.Count == 0
                ? "Известные процессы оверлеев не обнаружены."
                : "Возможные связанные процессы:\n\n" +
                  string.Join("\n", found.Distinct());

            OverlayResult.Text +=
                "\n\nНаличие процесса не означает, что оверлей активен.";

            Log("Проверка возможных оверлеев завершена.");
        }
        catch (Exception ex)
        {
            OverlayResult.Text = "Ошибка: " + ex.Message;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _monitorTimer.Stop();
        _priorityResetTimer.Stop();
        RestoreCs2Priority();

        base.OnClosed(e);
    }
}
