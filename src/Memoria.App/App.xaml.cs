using System;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Memoria.App.Services;
using Memoria.App.Theming;
using Memoria.App.ViewModels;
using Memoria.App.Views;
using Memoria.App.Windows;
using Memoria.Core;
using Memoria.Core.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Memoria.App;

/// 컴포지션 루트 + 계약 §9.4 부트스트랩 순서의 '기반'(누적 패치 대상).
/// 각 마일스톤(M5/M6/M7/M9)은 기존 호출을 보존하고, 표시된 위치에 자기 배선만 '추가'한다.
public partial class App : Application
{
    private ServiceProvider? _services;
    private InstalledUpdates.DesktopUpdateService? _updates;

    // M6 — 필드 추가(기존 M2 필드 보존)
    private ISingleInstanceService _singleInstance = null!;
    private IGlobalHotkeyService _hotkey = null!;
    private ITrayService _tray = null!;
    private IAutostartService _autostart = null!;
    private UiResponsivenessMonitor? _uiResponsiveness;
    private SystemLifecycleDiagnostics? _systemDiagnostics;

    // ExitApplication()과 OnExit()가 모두 라이프사이클 서비스를 정리하므로,
    // 정확히 한 번만 Dispose되도록 보장하는 가드.
    private bool _lifecycleServicesDisposed;
    private bool _exitInProgress;
    private bool _startupCompleted;

    protected override async void OnStartup(StartupEventArgs e)
    {
        // 현장 로그에서 WPF Render 콜백 하나가 48초간 UI와 창 이동을 막았다.
        // 이 앱은 GPU가 필요한 화면이 없으므로 드라이버/DWM 정체를 공유하지 않는
        // 소프트웨어 렌더링을 사용해 절전·로그온 복귀 후의 그래픽 교착을 차단한다.
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        base.OnStartup(e);

        // (0) PASS A — 전역 예외 핸들러(마지막 방어선). 부트스트랩보다 먼저 등록해
        //     이후 모든 단계의 미처리 예외를 로깅하고, 가능하면 계속 실행한다.
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        try
        {

        // (1) M2 — 데이터 디렉터리 보장.
        AppPaths.EnsureDirectories();
        var version = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        AppLog.Info($"Startup version={version} pid={Environment.ProcessId}" +
                    $" runtime={Environment.Version} os={Environment.OSVersion}" +
                    $" cpu_count={Environment.ProcessorCount} 64bit={Environment.Is64BitProcess}" +
                    $" render_mode={RenderOptions.ProcessRenderMode}");
        AppLog.Action("App.Startup", $"version={version} pid={Environment.ProcessId}");
        DatabaseDiagnostics.OperationCompleted = AppLog.Database;
        _uiResponsiveness = new UiResponsivenessMonitor(Dispatcher);
        try { _systemDiagnostics = new SystemLifecycleDiagnostics(); }
        catch (Exception ex) { AppLog.Error("SystemLifecycleDiagnostics.Start", ex); }

        // (2) M6 — SingleInstance: 두 번째 인스턴스면 pipe로 인자 전송 후 Shutdown.
        _singleInstance = new SingleInstanceService();
        if (!_singleInstance.TryAcquire())
        {
            AppLog.Warn("Startup existing instance detected; forwarding command");
            ForegroundHelper.AllowAny(); // 첫 인스턴스가 SetForegroundWindow 가능하도록
            var existingResponded = _singleInstance.SignalExistingInstance(PipeCommand.NewNote);
            _singleInstance.Dispose();
            if (existingResponded)
            {
                Shutdown();
                return;
            }

            AppLog.Warn("Startup existing instance did not acknowledge UI command");
            var recover = MessageBox.Show(
                "기존 Memoria 프로세스가 실행 중이지만 화면이 응답하지 않습니다.\n\n" +
                "기존 프로세스를 강제 종료하고 새로 시작할까요?\n" +
                "최근 입력은 복구 저널에서 다시 불러올 수 있습니다.",
                "Memoria 응답 없음 복구", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (recover != MessageBoxResult.Yes || !TryTerminateOtherInstances())
            {
                MessageBox.Show(
                    "기존 프로세스를 종료하지 못했습니다. 관리자 PowerShell에서 설치 스크립트를 실행하거나 Windows를 다시 시작해 주세요.",
                    "Memoria 시작 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown();
                return;
            }

            _singleInstance = new SingleInstanceService();
            var acquiredAfterRecovery = false;
            for (var attempt = 0; attempt < 20 && !acquiredAfterRecovery; attempt++)
            {
                acquiredAfterRecovery = _singleInstance.TryAcquire();
                if (!acquiredAfterRecovery) Thread.Sleep(100);
            }
            if (!acquiredAfterRecovery)
                throw new InvalidOperationException("응답 없는 기존 인스턴스를 종료했지만 단일 인스턴스 잠금을 확보하지 못했습니다.");
        }
        AppLog.Info("Startup stage=SingleInstanceAcquired");

        // 단일 인스턴스 IPC 수신 구독을 '즉시' 연결한다(서버 루프는 TryAcquire에서 이미 시작됨).
        // DI 빌드/DB 초기화 등 나머지 부트스트랩 중에 두 번째 인스턴스가 보내는 신호를 놓치지 않기 위함.
        // BeginInvoke로 디스패처 큐에 넣어, 시작이 끝나 MainWindow가 준비된 뒤 안전하게 실행되도록 한다.
        // (시작 초기에 신호가 와도 MainWindow가 아직 없으면 throw하지 않고 무시한다.)
        _singleInstance.CommandReceived += (_, cmd) =>
        {
            var operation = Dispatcher.InvokeAsync(() =>
            {
                // 시작 로딩 창은 Application.MainWindow가 될 수 있으므로 타입까지 확인한다.
                if (MainWindow is not Memoria.App.MainWindow) return;
                if (cmd == PipeCommand.NewNote) NewNoteForeground();
                else ShowMainWindow();
            });
            if (!operation.Task.Wait(TimeSpan.FromSeconds(2)))
                throw new TimeoutException("기존 Memoria UI가 2초 안에 포그라운드 명령에 응답하지 않았습니다.");
            operation.Task.GetAwaiter().GetResult();
        };

        // 메인 창이 준비되는 동안 즉시 피드백을 보여 준다. 이후 DB/백업 I/O는
        // 백그라운드에서 수행해 이 애니메이션과 Windows 메시지 처리가 멈추지 않게 한다.
        var loading = new LoadingWindow();
        loading.Show();
        await Dispatcher.Yield(DispatcherPriority.Loaded);

        // (3) M2 — DI 합성 + 서비스 로케이터 초기화. (M6/M7이 자기 서비스 등록을 이 블록에 추가)
        var sc = new ServiceCollection();
        sc.AddMemoriaCore(AppPaths.DatabaseFile);   // M1 Core: 초기화/리포지토리/서비스 + 단일 직렬 라이터(busy_timeout=5000)
        sc.AddSingleton<TimeProvider>(TimeProvider.System);
        sc.AddSingleton<IRecoveryJournal>(_ => new RecoveryJournal(AppPaths.RecoveryDirectory));
        sc.AddSingleton<Memoria.Core.Attachments.IAttachmentService>(
            _ => new Memoria.Core.Attachments.AttachmentService(AppPaths.DataDirectory));
        sc.AddSingleton<Memoria.App.Services.IMarkdownRenderer>(
            sp => new Memoria.App.Services.MarkdownRenderer(
                sp.GetRequiredService<Memoria.Core.Attachments.IAttachmentService>()));
        sc.AddSingleton<Memoria.Core.Sheets.ISpreadsheetReader>(
            sp => new Memoria.App.Services.GoogleSheetReader(sp.GetRequiredService<ISettingsRepository>()));
        sc.AddSingleton<IAutosaveService>(sp =>
        {
            var settings = sp.GetRequiredService<ISettingsRepository>();
            var ms = int.Parse(settings.GetOrDefault(SettingsKeys.AutosaveDebounceMs, "500"));
            return new DebounceAutosaveService(sp.GetRequiredService<TimeProvider>(), ms);
        });
        // M9 — MainViewModel 은 ISearchService + 하위 에디터 VM 팩토리(Func<>)를 요구한다.
        //      MS.DI 는 Func<T> 를 자동 해석하지 않으므로 명시적 팩토리로 등록한다.
        sc.AddTransient<ChecklistViewModel>();
        sc.AddSingleton<MainViewModel>(sp => new MainViewModel(
            sp.GetRequiredService<IGroupRepository>(),
            sp.GetRequiredService<INoteRepository>(),
            sp.GetRequiredService<IAutosaveService>(),
            sp.GetRequiredService<IRecoveryJournal>(),
            sp.GetRequiredService<TimeProvider>(),
            sp.GetRequiredService<ISearchService>(),
            () => sp.GetRequiredService<ChecklistViewModel>(),
            () => sp.GetRequiredService<WeeklyReportViewModel>(),
            () => sp.GetRequiredService<WorkEntriesViewModel>()));
        sc.AddSingleton<MainWindow>();
        // M4 — WPF 서비스 구현체 + WeeklyReportViewModel 등록.
        sc.AddSingleton<IClipboardService, WpfClipboardService>();
        sc.AddSingleton<IConfirmationDialogService, MessageBoxConfirmationDialogService>();
        // TimeProvider.System 은 위에서 이미 등록됨 → 중복 등록 금지.
        sc.AddTransient<WeeklyReportViewModel>();
        sc.AddSingleton<WorkEntriesViewModel>();
        // M5 — 그룹 CRUD 뷰모델 + 휴지통 뷰모델 등록.
        sc.AddTransient<GroupManagementViewModel>();
        sc.AddSingleton<TrashViewModel>();
        // M7 — 테마 서비스 + 설정 창 서비스 + 설정 뷰모델 등록.
        sc.AddSingleton<IThemeApplier, WpfThemeApplier>();
        sc.AddSingleton<ISystemThemeSource, SystemEventsThemeSource>();   // M6 message-only 창과 동일 프로세스 수명
        sc.AddSingleton<IThemeService, ThemeService>();
        sc.AddSingleton<IAutostartService, AutostartService>();           // 설정 창(SettingsViewModel)이 생성자 주입으로 요구
        sc.AddSingleton<ISettingsWindowService, SettingsWindowService>();
        sc.AddTransient<SettingsViewModel>();                             // 설정 창을 열 때마다 새 인스턴스
        sc.AddTransient<ClientsSettingsViewModel>();
        // M9 — 시작 안전 코디네이터 (무결성 점검 + 복원 + 일일 백업).
        sc.AddSingleton<IStartupSafetyCoordinator, StartupSafetyCoordinator>();
        _services = sc.BuildServiceProvider();
        AppServices.Initialize(_services);          // 계약 §9.2 — 이후 View/code-behind가 AppServices.Resolve<T>() 사용

        // (4) M2 + PASS A — DB 준비(파일/PRAGMA/마이그레이션/시드)를 예외로부터 보호한다.
        //     손상으로 EnsureReady가 실패하면 백업 복원(파일 수준) 후 1회 재시도하고,
        //     그래도 실패하면 손상 파일을 보존(.corrupt)한 채 새 DB로 계속한다.
        loading.SetStatus("데이터베이스를 확인하고 있습니다…");
        var databaseNotice = await Task.Run(PrepareDatabaseSafely);
        AppLog.Info("Startup stage=DatabaseReady");
        if (databaseNotice is not null)
            MessageBox.Show(loading, databaseNotice.Message, "Memoria 데이터 복구",
                MessageBoxButton.OK, databaseNotice.Image);

        // (5) + (6) M9 — 무결성 점검 → (손상 시) 최신 백업 복원 → 일일 백업 (계약 §9.4 step5/6).
        {
            var safetySettings = _services.GetRequiredService<ISettingsRepository>();
            var retentionCount = int.Parse(safetySettings.GetOrDefault(SettingsKeys.BackupRetentionCount, "7"));
            loading.SetStatus("데이터를 안전하게 백업하고 있습니다…");
            var coordinator = _services.GetRequiredService<IStartupSafetyCoordinator>();
            var safety = await Task.Run(() => coordinator.Run(retentionCount));
            if (!safety.DatabaseWasHealthy)
            {
                var msg = safety.RestoreSucceeded
                    ? "데이터베이스 손상을 감지하여 최근 정상 백업에서 복원했습니다."
                    : "데이터베이스 손상을 감지했으나 복원할 백업이 없습니다. 손상 파일은 격리되었습니다.";
                MessageBox.Show(loading, msg, "Memoria 데이터 복구",
                    MessageBoxButton.OK,
                    safety.RestoreSucceeded ? MessageBoxImage.Information : MessageBoxImage.Warning);
            }
        }
        // (7) M7 — 저장된 mode/preset/accent를 즉시 적용(시스템 모드 구독은 ThemeService 생성자가 수행).
        AppServices.Resolve<IThemeService>().Initialize();

        loading.SetStatus("메모를 불러오고 있습니다…");
        var vm = _services.GetRequiredService<MainViewModel>();
        var markdownSetting = await Task.Run(() => _services.GetRequiredService<ISettingsRepository>()
            .GetOrDefault(SettingsKeys.MarkdownEnabled, "true"));
        vm.MarkdownEnabled = !bool.TryParse(markdownSetting, out var markdownEnabled) || markdownEnabled;
        await vm.LoadGroupsAsync();

        // (8) M2 — 크래시 복구 저널 적용(§8.1): 보류 스냅샷이 있으면 사용자 확인 후 DB에 반영.
        var recovery = _services.GetRequiredService<IRecoveryJournal>();
        var pending = await Task.Run(recovery.DetectPending);
        if (pending.Count > 0)
        {
            var answer = MessageBox.Show(loading,
                $"비정상 종료로 저장되지 않은 메모 {pending.Count}건이 있습니다. 복구하시겠습니까?",
                "Memoria 복구", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes)
                await Task.Run(() => vm.ApplyRecovery(pending));
            else
                await Task.Run(() =>
                {
                    foreach (var s in pending) recovery.Clear(s.NoteId);
                });
        }

        // (9) M5 — 시작 시 보존기간 만료된 휴지통 항목을 영구삭제 (계약 §9.4 step 9).
        var trash = _services.GetRequiredService<TrashViewModel>();
        await Task.Run(trash.PurgeExpiredOnStartup);

        // (10) M6 — MainWindow 생성 + Tray/Hotkey/Autostart 배선.
        var window = _services.GetRequiredService<MainWindow>();
        window.DataContext = vm;
        MainWindow = window;

        var settings = AppServices.Resolve<ISettingsRepository>(); // 계약 §9.2
        var mainWindow = (MainWindow)MainWindow!;                   // M2가 생성·할당한 인스턴스 재사용

        _autostart = AppServices.Resolve<IAutostartService>();  // 계약 §9.2 — DI에서 단일 인스턴스 재사용
        _tray = new TrayService();
        _hotkey = new GlobalHotkeyService();

        // 자동시작 설정 동기화
        bool autostartWanted = bool.Parse(settings.GetOrDefault(SettingsKeys.Autostart, "true"));
        if (autostartWanted) _autostart.Enable(); else _autostart.Disable();

        // 트레이
        _tray.Initialize();
        _tray.ToggleRequested += (_, _) => ToggleMainWindow();
        _tray.NewNoteRequested += (_, _) => NewNoteForeground();
        _tray.OpenRequested += (_, _) => ShowMainWindow();
        _tray.SettingsRequested += (_, _) => mainWindow.ViewModel.OpenSettingsCommand.Execute(null); // 계약 §9.3 (M2 스텁, 본문 M7)
        _tray.ExitRequested += (_, _) => ExitApplication();

        // 전역 단축키
        string hotkeyStr = settings.GetOrDefault(SettingsKeys.HotkeyNewNote, "Ctrl+Alt+N");
        _hotkey.HotkeyPressed += (_, _) => NewNoteForeground();
        _hotkey.Register(hotkeyStr); // 등록 실패 시 false 반환(재지정 UI는 M7)

        // 단일 인스턴스 IPC 수신 구독은 (2)에서 이미 연결됨(구독 누락 레이스 방지).

        // (11) M6 — 표시. (closeToTray/autostart 정책에 따라 트레이 시작으로 분기 — 기본은 Show)
        window.Show();
        loading.Close();
        _startupCompleted = true;
        var updateTray = (TrayService)_tray;
        _updates = new InstalledUpdates.DesktopUpdateService("Memoria", "leesh0829/Memoria",
            message => MessageBox.Show(message, "Memoria", MessageBoxButton.YesNo) == MessageBoxResult.Yes,
            message => MessageBox.Show(message, "Memoria"), updateTray.RecommendUpdate,
            () => { ExitApplication(); return Task.CompletedTask; }, memoria: true,
            prepareShutdown: async () =>
            {
                // Explicitly finish queued saves before initiating the existing exit lifecycle.
                if (mainWindow.ViewModel.CurrentEditor is ChecklistViewModel checklist) await checklist.FlushSavesAsync();
                var autosave = _services?.GetService<IAutosaveService>();
                if (autosave is not null) await Task.Run(autosave.FlushAll);
            });
        updateTray.CheckUpdatesRequested += async (_, _) => await _updates.CheckAsync(true);
        _ = _updates.CheckAsync(false);
        AppLog.Info("Startup stage=MainWindowShown");
        }
        catch (Exception ex)
        {
            AppLog.Error("Startup.Fatal", ex);
            try
            {
                MessageBox.Show(
                    $"Memoria를 시작하지 못했습니다.\n\n{ex.Message}\n\n로그: {AppPaths.DataDirectory}",
                    "Memoria 시작 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { /* 오류 안내 실패는 무시 */ }
            Shutdown();
        }
    }

    // -----------------------------------------------------------------
    // PASS A — 데이터 안전: 손상 DB 부트스트랩 보호 + 전역 예외 핸들러
    // -----------------------------------------------------------------

    /// EnsureReady를 보호한다. 실패 시: 최신 정상 백업에서 파일 수준 복원 → 1회 재시도.
    /// 복원할 백업이 없으면 손상 파일을 .corrupt로 격리하고 새 DB로 계속한다(데이터 유실 안내).
    private sealed record StartupNotice(string Message, MessageBoxImage Image);

    private StartupNotice? PrepareDatabaseSafely()
    {
        try
        {
            _services!.GetRequiredService<IDatabaseInitializer>().EnsureReady();
            return null; // 정상 경로
        }
        catch (Exception ex)
        {
            AppLog.Error("Bootstrap.EnsureReady", ex);
        }

        // 1차 실패 — 최신 정상 백업에서 복원 시도.
        var restored = false;
        try
        {
            restored = _services!.GetRequiredService<IBackupService>().TryRestoreFromLatestBackup();
        }
        catch (Exception ex)
        {
            AppLog.Error("Bootstrap.TryRestoreFromLatestBackup", ex);
        }

        // 복원할 정상 백업이 없으면 손상 파일을 파일 수준으로 격리(새 DB로 계속).
        if (!restored) QuarantineDatabaseFiles();

        // 복원/격리 후 1회 재시도.
        try
        {
            _services!.GetRequiredService<IDatabaseInitializer>().EnsureReady();
            return new StartupNotice(
                restored
                    ? "데이터베이스 손상을 감지하여 최근 정상 백업에서 복원했습니다."
                    : "데이터베이스가 손상되어 복원할 백업이 없습니다. 손상 파일은 보존(.corrupt)되었고 새 데이터베이스로 시작합니다.",
                restored ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            AppLog.Error("Bootstrap.EnsureReady.Retry", ex);
            return new StartupNotice(
                "데이터베이스를 준비하지 못했습니다. 일부 기능이 정상 동작하지 않을 수 있습니다.",
                MessageBoxImage.Error);
        }
    }

    /// 손상 DB 파일(.db/-wal/-shm)을 파일 수준으로 *.corrupt 격리한다(팩토리 의존 없음).
    private static void QuarantineDatabaseFiles()
    {
        try
        {
            var dbPath = AppPaths.DatabaseFile;
            var stamp = DateTimeOffset.Now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                var src = dbPath + suffix;
                if (File.Exists(src))
                    File.Move(src, $"{dbPath}{suffix}.{stamp}.corrupt", overwrite: true);
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Bootstrap.QuarantineDatabaseFiles", ex);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("DispatcherUnhandledException", e.Exception);
        AppLog.Warn($"DispatcherUnhandledException context {AppLog.CaptureActivitySnapshot()}");
        if (!_startupCompleted)
        {
            e.Handled = true;
            Dispatcher.BeginInvoke(new Action(Shutdown));
            return;
        }
        try
        {
            MessageBox.Show(
                "예기치 않은 오류가 발생했지만 계속 실행합니다.\n문제가 반복되면 앱을 재시작하세요.",
                "Memoria", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch
        {
            // 안내 다이얼로그 실패는 무시.
        }
        e.Handled = true; // 마지막 방어선 — 가능하면 계속 실행
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex) AppLog.Error("AppDomain.UnhandledException", ex);
        else AppLog.Warn("AppDomain.UnhandledException (non-Exception object)");
        AppLog.Warn($"AppDomain.UnhandledException context {AppLog.CaptureActivitySnapshot()}");
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AppLog.Error("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 계약 §9.4 OnExit
        _uiResponsiveness?.Dispose();
        _systemDiagnostics?.Dispose();
        try
        {
            // 종료 중 DB 쓰기 락이나 파일 시스템이 멎어도 WPF Dispatcher를 무기한
            // 붙잡지 않는다. 정리가 제한 시간을 넘기면 OS 프로세스 종료에 맡긴다.
            var cleanup = Task.Run(() =>
            {
                if (!_exitInProgress)
                    _services?.GetService<IAutosaveService>()?.FlushAll();             // OS 강제 종료 등 우회 경로
                (_services?.GetService<IThemeService>() as IDisposable)?.Dispose();    // SystemEvents 구독 해제
                _services?.Dispose();                                                   // PASSIVE 체크포인트 후 연결 종료
            });
            if (!cleanup.Wait(TimeSpan.FromSeconds(2)))
                AppLog.Warn("Shutdown cleanup exceeded 2000ms; process exit will release remaining handles");
        }
        catch (Exception ex)
        {
            AppLog.Error("Shutdown.Dispose", ex);
        }
        finally
        {
            DisposeLifecycleServices();                                                 // mutex/pipe는 실패와 무관하게 해제
            DatabaseDiagnostics.OperationCompleted = null;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
            AppLog.Info("Shutdown stage=OnExitComplete");
            AppLog.Flush(TimeSpan.FromMilliseconds(500));
            base.OnExit(e);
        }
    }

    // -----------------------------------------------------------------
    // M6 헬퍼 — 포그라운드 메모 생성 / 창 표시 / 토글 / 종료
    // -----------------------------------------------------------------

    private void NewNoteForeground()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (MainWindow is not Memoria.App.MainWindow mainWindow) return;
            mainWindow.ViewModel.NewPlainNoteWithLoadingCommand.Execute(null);
            ShowMainWindow();
        });
    }

    private void ShowMainWindow()
    {
        var mainWindow = (MainWindow)MainWindow!;
        if (!mainWindow.IsVisible) mainWindow.Show();
        if (mainWindow.WindowState == WindowState.Minimized)
            mainWindow.WindowState = WindowState.Normal;
        mainWindow.Activate();
        var handle = new WindowInteropHelper(mainWindow).Handle;
        ForegroundHelper.BringToFront(handle);
    }

    private void ToggleMainWindow()
    {
        var mainWindow = (MainWindow)MainWindow!;
        if (mainWindow.IsVisible && mainWindow.WindowState != WindowState.Minimized)
            mainWindow.Hide();
        else
            ShowMainWindow();
    }

    internal void RequestExit() => ExitApplication();

    private async void ExitApplication()
    {
        if (_exitInProgress) return;
        _exitInProgress = true;
        try
        {
            var mainWindow = MainWindow as Memoria.App.MainWindow;
            var checklist = mainWindow?.ViewModel.CurrentEditor as ChecklistViewModel;
            if (mainWindow is not null)
            {
                mainWindow.AllowClose = true;
                mainWindow.Hide();    // 즉시 닫힌 것으로 보이고 저장은 백그라운드에서 마무리
            }
            if (checklist is not null)
            {
                try
                {
                    await checklist.FlushSavesAsync().WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (TimeoutException)
                {
                    AppLog.Warn("Shutdown checklist flush exceeded 2000ms; recovery journal remains available");
                }
            }
            var autosave = _services?.GetService<IAutosaveService>();
            if (autosave is not null)
            {
                using var perf = AppLog.Measure("Shutdown.FlushAutosave");
                try
                {
                    await Task.Run(autosave.FlushAll).WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (TimeoutException)
                {
                    AppLog.Warn("Shutdown autosave flush exceeded 2000ms; recovery journal remains available");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Shutdown.Flush", ex);
        }
        finally
        {
            DisposeLifecycleServices();
            Shutdown();
        }
    }

    /// Hotkey/Tray/SingleInstance를 정확히 한 번만 Dispose한다.
    /// ExitApplication()이 먼저 호출되고 Shutdown()→OnExit()가 다시 호출하더라도 이중 Dispose를 방지한다.
    private void DisposeLifecycleServices()
    {
        if (_lifecycleServicesDisposed) return;
        _lifecycleServicesDisposed = true;
        _hotkey?.Dispose();         // (M6) 전역 단축키 해제
        _tray?.Dispose();           // (M6) 트레이 아이콘 제거
        _singleInstance?.Dispose(); // (M6) Mutex/pipe 해제
    }

    private static bool TryTerminateOtherInstances()
    {
        var current = Process.GetCurrentProcess();
        var allStopped = true;
        foreach (var process in Process.GetProcessesByName(current.ProcessName))
        {
            using (process)
            {
                if (process.Id == current.Id) continue;
                try
                {
                    AppLog.Warn($"Startup terminating unresponsive instance pid={process.Id}");
                    process.Kill(entireProcessTree: true);
                    if (!process.WaitForExit(3000)) allStopped = false;
                }
                catch (Exception ex)
                {
                    AppLog.Error($"Startup.TerminateExisting pid={process.Id}", ex);
                    allStopped = false;
                }
            }
        }
        return allStopped;
    }
}
