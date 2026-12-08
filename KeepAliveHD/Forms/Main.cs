#region Using Directives
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using KeepAliveHD.BaseClasses;
using Microsoft.Win32;
#endregion

namespace KeepAliveHD.Forms
{
    public partial class Main : Form
    {
        #region Members

        private enum EngineStatus
        {
            Stopped,
            Started,
        }

        private bool _timersEnabled = true;

        private SortedList<string, Timer> _timers = new SortedList<string, Timer>();

        private uint _idleTime = 0;

        private uint _disableWritingAfter = 0;

        private uint _disableReadingAfter = 0;

        private bool _userInactiveWriting = false;

        private bool _userInactiveReading = false;

        private bool _close = false;

        private bool _minimize = false;

        private bool _startHiddenInTray = false;

        private bool _restoringFromTray = false;

        private DateTime? _resumedFromSleep = null;

        private bool _backgroundWorkPaused = false;

        private bool _restoreTimersAfterPause = false;

        private ManagementEventWatcher InsertWatcher;

        private ManagementEventWatcher RemoveWatcher;

        private readonly HashSet<string> _inFlightDrives = new HashSet<string>( StringComparer.OrdinalIgnoreCase );

        private bool _onlineCheckInProgress = false;

        private readonly Timer _countdownTimer = new Timer();

        private readonly Timer _onlineStatusTimer = new Timer();

        private const int OnlineStatusCheckIntervalMs = 30000;

        private const int ReadCandidateMaxCount = 64;

        private const int ReadCandidateMaxDirectories = 128;

        private const int ReadCandidatePerDirectoryCap = 8;

        private static readonly TimeSpan ReadCandidateCacheDuration = TimeSpan.FromMinutes( 10 );

        private static readonly TimeSpan FallbackLogThrottleDuration = TimeSpan.FromMinutes( 10 );

        private readonly ConcurrentDictionary<string, CachedDriveFiles> _readableFileCache =
            new ConcurrentDictionary<string, CachedDriveFiles>( StringComparer.OrdinalIgnoreCase );

        private readonly ConcurrentDictionary<string, DateTime> _fallbackLogTimestamps =
            new ConcurrentDictionary<string, DateTime>( StringComparer.OrdinalIgnoreCase );

        private readonly Dictionary<DataGridView, int> _lastGridClientWidths = new Dictionary<DataGridView, int>();

        private bool _connectedGridInitialFitDone = false;

        private sealed class CachedDriveFiles
        {
            public DateTime CachedAtUtc { get; set; }

            public List<string> Files { get; set; }
        }

        #endregion

        #region Constructors

        public Main( bool minimize )
        {
            InitializeComponent();

            _minimize = minimize;
            _startHiddenInTray = _minimize && AppConfiguration.HideInTray;

            if ( _startHiddenInTray )
            {
                ShowInTaskbar = false;
                WindowState = FormWindowState.Minimized;
            }

            ConfigureDataGridViews();

            _countdownTimer.Interval = 1000;
            _countdownTimer.Tick += CountdownTimer_Tick;
            _onlineStatusTimer.Interval = OnlineStatusCheckIntervalMs;
            _onlineStatusTimer.Tick += OnlineStatusTimer_Tick;
            chkShowCountdownTimer.CheckedChanged += chkShowCountdownTimer_CheckedChanged;
            chkTurnOffWhenUserInactiveReading.CheckedChanged += chkTurnOffWhenUserInactiveReading_CheckedChanged;
            numTimeAmountReading.ValueChanged += numTimeAmountReading_ValueChanged;
            cboTimeUnitReading.SelectedIndexChanged += cboTimeUnitReading_SelectedIndexChanged;
        }

        #endregion

        #region Events

        #region Form

        protected override void OnLoad( EventArgs e )
        {
            try
            {
                if ( _minimize && !_startHiddenInTray )
                    this.WindowState = FormWindowState.Minimized;

                dgDrives.AutoGenerateColumns = dgConnectedDrives.AutoGenerateColumns = false;
                dgConnectedDrives.CellFormatting += dgConnectedDrives_CellFormatting;

                Database.DatabaseManager.Load();

                cboTimeUnitWriting.Items.Add( new ComboBoxItem( "minutes", "m" ) );
                cboTimeUnitWriting.Items.Add( new ComboBoxItem( "hours", "h" ) );
                cboTimeUnitWriting.SelectedIndex = 0;
                cboTimeUnitReading.Items.Add( new ComboBoxItem( "minutes", "m" ) );
                cboTimeUnitReading.Items.Add( new ComboBoxItem( "hours", "h" ) );
                cboTimeUnitReading.SelectedIndex = 0;

                FillSettings();

                InitialiseTimers( this.WritingEnabled );

                LoadDrives();
                FitFlexColumnToGrid( dgDrives, DrivesVolumeName );

                tsDrives.Visible = tsConnectedDrives.Visible = true;

                UpdateIdleMonitoringState();
                _onlineStatusTimer.Enabled = true;

                SetMinimizeMode();

                WqlEventQuery insertQuery = new WqlEventQuery( "SELECT * FROM __InstanceCreationEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_USBHub'" );
                InsertWatcher = new ManagementEventWatcher( insertQuery );
                InsertWatcher.EventArrived += new EventArrivedEventHandler( DeviceInsertedEvent );
                InsertWatcher.Start();

                WqlEventQuery removeQuery = new WqlEventQuery( "SELECT * FROM __InstanceDeletionEvent WITHIN 2 WHERE TargetInstance ISA 'Win32_USBHub'" );
                RemoveWatcher = new ManagementEventWatcher( removeQuery );
                RemoveWatcher.EventArrived += new EventArrivedEventHandler( DeviceRemovedEvent );
                RemoveWatcher.Start();

                SystemEvents.PowerModeChanged += OnPowerChange;
                SystemEvents.SessionEnding += OnSessionEnding;

                var version = this.GetType().Assembly.GetName().Version;
                lblAppVersion.Text = string.Format( "{0}.{1}.{2} beta", version.Major, version.Minor, version.Build );
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
                MessageBox.Show( exc.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1 );
            }

            base.OnLoad( e );
        }

        private void Main_FormClosing( object sender, FormClosingEventArgs e )
        {
            if ( e.CloseReason == CloseReason.UserClosing && chkMinimizeOnClose.Checked && !_close )
            {
                e.Cancel = true;
                this.WindowState = FormWindowState.Minimized;
                SetMinimizeMode();
                return;
            }

            PauseBackgroundWork( false );
        }

        private void Main_FormClosed( object sender, FormClosedEventArgs e )
        {
            try
            {
                if ( RemoveWatcher != null )
                {
                    RemoveWatcher.Stop();
                    RemoveWatcher.Dispose();
                }

                if ( InsertWatcher != null )
                {
                    InsertWatcher.Stop();
                    InsertWatcher.Dispose();
                }

                SystemEvents.PowerModeChanged -= OnPowerChange;
                SystemEvents.SessionEnding -= OnSessionEnding;
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
            }

            tmrIdle.Enabled = false;
            _countdownTimer.Enabled = false;
            _onlineStatusTimer.Enabled = false;
            _countdownTimer.Dispose();
            _onlineStatusTimer.Dispose();

            foreach ( var timer in _timers )
            {
                timer.Value.Enabled = false;
                timer.Value.Tick -= timer_Tick;
                timer.Value.Dispose();
            }

            _timers.Clear();
        }

        private async void tabMain_SelectedIndexChanged( object sender, EventArgs e )
        {
            if ( tabMain.SelectedTab == tabPageDriveInfo )
            {
                await LoadConnectedDrivesAsync();
            }
        }

        private void Main_Resize( object sender, EventArgs e )
        {
            SetMinimizeMode();
        }

        private void ctxTrayShow_Click( object sender, EventArgs e )
        {
            ShowMainWindow();
        }

        private void ctxTrayClose_Click( object sender, EventArgs e )
        {
            _close = true;
            Close();
        }

        private void ntfTray_MouseUp( object sender, MouseEventArgs e )
        {
            if ( e.Button == MouseButtons.Left )
            {
                ShowMainWindow();
            }
            else if ( e.Button == MouseButtons.Right )
            {
                ntfTray.ContextMenuStrip = ctxTray;
                MethodInfo mi = typeof( NotifyIcon ).GetMethod( "ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic );
                mi.Invoke( ntfTray, null );
            }
        }

        private async void btnConnectedDriveRefresh_Click( object sender, EventArgs e )
        {
            await LoadConnectedDrivesAsync();
        }

        private void lnkHomepage_LinkClicked( object sender, LinkLabelLinkClickedEventArgs e )
        {
            OpenWithShell( "https://github.com/stsrki/keepalivehd" );
        }

        private void lnkIssues_LinkClicked( object sender, LinkLabelLinkClickedEventArgs e )
        {
            OpenWithShell( "https://github.com/stsrki/keepalivehd/issues" );
        }

        private void lnkDonations_LinkClicked( object sender, LinkLabelLinkClickedEventArgs e )
        {
            OpenWithShell( "https://www.patreon.com/mladenmacanovic" );
        }

        private void btnOpenLogDir_Click( object sender, EventArgs e )
        {
            try
            {
                string directory = Path.GetDirectoryName( LogManager.LogFullPath );

                if ( Directory.Exists( directory ) )
                    OpenWithShell( directory );
            }
            catch
            {
            }
        }

        #endregion

        #region Timers

        private void InitialiseTimers( bool enabled, bool runImmediately = true )
        {
            var driveInfoList = Database.DatabaseManager.GetAll();
            var configuredDrives = new HashSet<string>( driveInfoList.Select( d => d.Drive ), StringComparer.Ordinal );
            var staleTimerDrives = _timers.Keys.Where( k => !configuredDrives.Contains( k ) ).ToArray();

            if ( staleTimerDrives.Length > 0 )
                RemoveTimer( staleTimerDrives );

            foreach ( var driveInfo in driveInfoList )
            {
                if ( !_timers.ContainsKey( driveInfo.Drive ) )
                {
                    _timers.Add( driveInfo.Drive, new Timer() );

                    _timers[driveInfo.Drive].Tick += new EventHandler( timer_Tick );
                }

                Timer timer = _timers[driveInfo.Drive];
                timer.Tag = driveInfo;

                switch ( driveInfo.TimeUnit )
                {
                    case "s":
                        timer.Interval = driveInfo.TimeInterval * 1000;
                        break;
                    case "m":
                        timer.Interval = ( driveInfo.TimeInterval * 60 ) * 1000;
                        break;
                    case "h":
                        timer.Interval = ( driveInfo.TimeInterval * 60 * 60 ) * 1000;
                        break;
                    default:
                        timer.Interval = ( driveInfo.TimeInterval * 60 ) * 1000; // minutes by default
                        break;
                }

                bool driveEnabled = IsDriveOperationEnabled( driveInfo, enabled );

                if ( driveEnabled )
                {
                    if ( runImmediately )
                        _ = ManageDriveOperationAsync( driveInfo );

                    ScheduleNextRun( timer, driveInfo );
                }
                else
                {
                    driveInfo.NextRunAt = null;
                }

                timer.Enabled = driveEnabled;
            }

            _timersEnabled = driveInfoList.Any( x => IsDriveOperationEnabled( x, enabled ) );

            UpdateTrayStatusIcon( enabled );
        }

        private void RemoveTimer( params string[] drives )
        {
            foreach ( string drive in drives )
            {
                if ( _timers.ContainsKey( drive ) )
                {
                    Timer timer = _timers[drive];
                    timer.Enabled = false;
                    timer.Tick -= timer_Tick;
                    timer.Dispose();
                    _timers.Remove( drive );
                }
            }
        }

        private async void timer_Tick( object sender, EventArgs e )
        {
            if ( sender is Timer timer && timer.Tag is Database.DriveInfo driveInfo )
            {
                ScheduleNextRun( timer, driveInfo );
                await ManageDriveOperationAsync( driveInfo );
            }
        }

        private async void OnlineStatusTimer_Tick( object sender, EventArgs e )
        {
            if ( _backgroundWorkPaused || _onlineCheckInProgress || IsDisposed || !this.WritingEnabled )
                return;

            _onlineCheckInProgress = true;

            try
            {
                // Only probe drives that are actively enabled; avoid waking suspended or inactive-paused drives
                var drives = Database.DatabaseManager.GetAll()
                    .Where( d => IsDriveOperationEnabled( d ) )
                    .ToList();

                if ( drives.Count == 0 )
                    return;

                bool ignoreVolumeNames = AppConfiguration.IgnoreVolumeNames;
                var driveSnapshots = drives.Select( d => new
                {
                    DriveInfo = d,
                    DrivePath = Helpers.NormalizeDrivePath( d.Drive ),
                    VolumeNames = d.VolumeNames != null ? new List<string>( d.VolumeNames ) : new List<string>()
                } ).ToList();

                var availabilityResults = await Task.Run( () =>
                    driveSnapshots.Select( s => new
                    {
                        s.DriveInfo,
                        IsAvailable = IsDriveAvailable( s.DrivePath, s.VolumeNames, ignoreVolumeNames )
                    } ).ToList() );

                if ( IsDisposed || _backgroundWorkPaused )
                    return;

                bool statusChanged = false;
                var newlyAvailableDrives = new List<Database.DriveInfo>();

                foreach ( var result in availabilityResults )
                {
                    var driveInfo = result.DriveInfo;
                    bool isAvailable = result.IsAvailable;

                    if ( isAvailable == driveInfo.Connected )
                        continue;

                    driveInfo.Connected = isAvailable;
                    statusChanged = true;

                    if ( !isAvailable )
                        continue;

                    if ( !IsDriveOperationEnabled( driveInfo ) )
                        continue;

                    if ( !_timers.ContainsKey( driveInfo.Drive ) )
                        continue;

                    Timer timer = _timers[driveInfo.Drive];
                    ScheduleNextRun( timer, driveInfo );
                    timer.Enabled = true;
                    newlyAvailableDrives.Add( driveInfo );
                }

                if ( statusChanged )
                {
                    UpdateTrayStatusIcon( this.WritingEnabled );
                    RefreshDriveStatus();
                }

                foreach ( var driveInfo in newlyAvailableDrives )
                {
                    await ManageDriveOperationAsync( driveInfo );
                }
            }
            catch ( Exception exc )
            {
                LogManager.Write( "Online status check failed: {0}", exc.Message );
            }
            finally
            {
                _onlineCheckInProgress = false;
            }
        }

        private async Task ManageDriveOperationAsync( Database.DriveInfo driveInfo )
        {
            if ( driveInfo == null || _backgroundWorkPaused || IsDisposed )
                return;

            if ( _resumedFromSleep != null )
            {
                if ( ( DateTime.Now - _resumedFromSleep.Value ).TotalSeconds > 15 )
                    _resumedFromSleep = null;
                else
                    return;
            }

            string drivePath = Helpers.NormalizeDrivePath( driveInfo.Drive );

            if ( string.IsNullOrEmpty( drivePath ) || !_inFlightDrives.Add( drivePath ) )
                return;

            bool previousConnected = driveInfo.Connected;
            string operation = driveInfo.Operation;
            List<string> expectedVolumeNames = driveInfo.VolumeNames != null
                ? new List<string>( driveInfo.VolumeNames )
                : new List<string>();
            bool ignoreVolumeNames = AppConfiguration.IgnoreVolumeNames;
            bool safeWriting = AppConfiguration.SafeWriting;
            bool deleteTextFile = AppConfiguration.DeleteTextFile;

            try
            {
                bool isConnected = await Task.Run( () => ExecuteDriveOperationCore(
                    driveInfo,
                    drivePath,
                    operation,
                    expectedVolumeNames,
                    ignoreVolumeNames,
                    safeWriting,
                    deleteTextFile ) );

                if ( IsDisposed )
                    return;

                driveInfo.Connected = isConnected;

                if ( previousConnected != driveInfo.Connected )
                {
                    UpdateTrayStatusIcon( this.WritingEnabled );
                    RefreshDriveStatus();
                }
            }
            finally
            {
                _inFlightDrives.Remove( drivePath );
            }
        }

        private bool ExecuteDriveOperationCore(
            Database.DriveInfo driveInfo,
            string drivePath,
            string operation,
            List<string> expectedVolumeNames,
            bool ignoreVolumeNames,
            bool safeWriting,
            bool deleteTextFile )
        {
            string volumeName = string.Empty;

            try
            {
                if ( !ignoreVolumeNames )
                    volumeName = Helpers.GetVolumeIdentity( drivePath );
            }
            catch ( Exception exc )
            {
                LogManager.Write( "Failed to resolve volume identity for '{0}': {1}", drivePath, exc.Message );
            }

            if ( !Directory.Exists( drivePath ) || ( !ignoreVolumeNames && !expectedVolumeNames.Contains( volumeName ) ) )
                return false;

            try
            {
                if ( operation == "r" )
                {
                    ReadRandomSectorFromDrive( drivePath );
                }
                else
                {
                    var fileName = Helpers.GetKeepAliveFilePath( drivePath );
                    WriteKeepAliveFile( fileName, safeWriting );

                    if ( deleteTextFile && File.Exists( fileName ) )
                    {
                        File.Delete( fileName );
                    }
                }
            }
            catch ( Exception exc )
            {
                LogDriveOperationError( driveInfo, drivePath, exc );
            }

            return true;
        }

        private void ReadRandomSectorFromDrive( string drivePath )
        {
            List<string> candidates = GetOrRefreshReadableFiles( drivePath, forceRefresh: false );

            if ( candidates.Count == 0 )
            {
                LogManager.Write( "Drive '{0}' read skipped: no readable non-empty files found.", drivePath );
                return;
            }

            if ( TryReadFromCandidates( drivePath, candidates, out Exception lastException ) )
                return;

            // Cached file list may be stale (deleted/moved files); refresh once before reporting failure
            _readableFileCache.TryRemove( drivePath, out _ );
            candidates = GetOrRefreshReadableFiles( drivePath, forceRefresh: true );

            if ( candidates.Count > 0 )
            {
                if ( TryReadFromCandidates( drivePath, candidates, out Exception retryException ) )
                    return;

                if ( retryException != null )
                    lastException = retryException;
            }

            if ( lastException != null )
                throw lastException;
        }

        private List<string> GetOrRefreshReadableFiles( string drivePath, bool forceRefresh )
        {
            DateTime nowUtc = DateTime.UtcNow;

            if ( !forceRefresh
                 && _readableFileCache.TryGetValue( drivePath, out CachedDriveFiles cached )
                 && cached.Files != null
                 && cached.Files.Count > 0
                 && ( nowUtc - cached.CachedAtUtc ) < ReadCandidateCacheDuration )
            {
                return new List<string>( cached.Files );
            }

            var scanned = FindReadableFiles( drivePath, ReadCandidateMaxCount, ReadCandidateMaxDirectories );

            if ( scanned.Count > 0 )
            {
                _readableFileCache[drivePath] = new CachedDriveFiles
                {
                    CachedAtUtc = nowUtc,
                    Files = scanned
                };
            }

            return new List<string>( scanned );
        }

        private bool TryReadFromCandidates( string drivePath, List<string> candidates, out Exception lastException )
        {
            lastException = null;

            // Shuffle candidates so a single locked file does not block keep-alive reads
            for ( int i = candidates.Count - 1; i > 0; i-- )
            {
                int j = Random.Shared.Next( i + 1 );
                (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
            }

            int sectorSize = Helpers.GetVolumeSectorSize( drivePath );
            int readSize = sectorSize >= 4096
                ? sectorSize
                : ( ( 4096 + sectorSize - 1 ) / sectorSize ) * sectorSize;

            foreach ( string fileName in candidates )
            {
                try
                {
                    if ( TryReadUnbufferedSector( fileName, sectorSize, readSize ) )
                        return true;
                }
                catch ( Exception exc ) when ( exc is IOException || exc is UnauthorizedAccessException || exc is NotSupportedException )
                {
                    lastException = exc;
                    LogFallbackReadWarning( drivePath, fileName, exc );

                    // Fallback for UNC shares or compressed/encrypted files where FILE_FLAG_NO_BUFFERING is unsupported
                    try
                    {
                        if ( TryReadBufferedFallback( fileName, readSize ) )
                            return true;
                    }
                    catch ( Exception fallbackExc )
                    {
                        lastException = fallbackExc;
                    }
                }
                catch ( Exception exc )
                {
                    lastException = exc;
                }
            }

            return false;
        }

        private void LogFallbackReadWarning( string drivePath, string fileName, Exception exc )
        {
            DateTime nowUtc = DateTime.UtcNow;

            if ( _fallbackLogTimestamps.TryGetValue( drivePath, out DateTime lastLoggedUtc )
                 && ( nowUtc - lastLoggedUtc ) < FallbackLogThrottleDuration )
            {
                return;
            }

            _fallbackLogTimestamps[drivePath] = nowUtc;
            LogManager.Write(
                "Drive '{0}' unbuffered read failed for '{1}' ({2}); falling back to buffered read.",
                drivePath,
                fileName,
                exc.Message );
        }

        private static bool TryReadUnbufferedSector( string fileName, int sectorSize, int readSize )
        {
            using ( var handle = File.OpenHandle(
                fileName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                NativeMethods.FileFlagNoBuffering ) )
            {
                long fileLength = RandomAccess.GetLength( handle );

                if ( fileLength <= 0 )
                    return false;

                long blockCount = Math.Max( 1L, fileLength / readSize );
                long randomBlock = Random.Shared.NextInt64( blockCount );
                long offset = randomBlock * readSize;

                int alignment = Math.Max( 4096, sectorSize );
                byte[] rawBuffer = new byte[readSize + alignment];
                GCHandle pinnedHandle = GCHandle.Alloc( rawBuffer, GCHandleType.Pinned );

                try
                {
                    nint baseAddress = pinnedHandle.AddrOfPinnedObject();
                    int remainder = unchecked( (int)( (nuint)baseAddress % (nuint)alignment ) );
                    int bufferOffset = remainder == 0 ? 0 : alignment - remainder;
                    Span<byte> alignedBuffer = new Span<byte>( rawBuffer, bufferOffset, readSize );

                    return RandomAccess.Read( handle, alignedBuffer, offset ) > 0;
                }
                finally
                {
                    pinnedHandle.Free();
                }
            }
        }

        private static bool TryReadBufferedFallback( string fileName, int readSize )
        {
            byte[] buffer = new byte[readSize];

            using ( var reader = new FileStream(
                fileName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                buffer.Length,
                FileOptions.RandomAccess ) )
            {
                if ( reader.Length <= 0 )
                    return false;

                long offset = Random.Shared.NextInt64( reader.Length );
                reader.Seek( offset, SeekOrigin.Begin );
                return reader.Read( buffer, 0, Math.Min( buffer.Length, (int)Math.Min( int.MaxValue, reader.Length - offset ) ) ) > 0;
            }
        }

        private static List<string> FindReadableFiles( string rootPath, int maxCandidates, int maxDirectoriesToScan )
        {
            var largeResults = new List<string>( maxCandidates );
            var smallResults = new List<string>( maxCandidates );
            var overflowResults = new List<string>( maxCandidates );
            var fileOptions = new System.IO.EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
            };

            CollectNonEmptyFiles( rootPath, fileOptions, largeResults, smallResults, overflowResults, maxCandidates );

            if ( largeResults.Count >= maxCandidates )
                return largeResults;

            var queue = new Queue<string>();
            var dirOptions = new System.IO.EnumerationOptions
            {
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
            };

            try
            {
                foreach ( string subDir in Directory.EnumerateDirectories( rootPath, "*", dirOptions ) )
                    queue.Enqueue( subDir );
            }
            catch
            {
                return MergeCandidateTiers( largeResults, smallResults, overflowResults, maxCandidates );
            }

            int scannedDirs = 0;

            while ( queue.Count > 0 && scannedDirs < maxDirectoriesToScan && largeResults.Count < maxCandidates )
            {
                string currentDir = queue.Dequeue();
                scannedDirs++;

                CollectNonEmptyFiles( currentDir, fileOptions, largeResults, smallResults, overflowResults, maxCandidates );

                if ( largeResults.Count >= maxCandidates )
                    break;

                try
                {
                    foreach ( string subDir in Directory.EnumerateDirectories( currentDir, "*", dirOptions ) )
                    {
                        if ( scannedDirs + queue.Count >= maxDirectoriesToScan )
                            break;

                        queue.Enqueue( subDir );
                    }
                }
                catch
                {
                }
            }

            return MergeCandidateTiers( largeResults, smallResults, overflowResults, maxCandidates );
        }

        private static List<string> MergeCandidateTiers(
            List<string> largeResults,
            List<string> smallResults,
            List<string> overflowResults,
            int maxCandidates )
        {
            var merged = new List<string>( Math.Min( maxCandidates, largeResults.Count + smallResults.Count + overflowResults.Count ) );
            merged.AddRange( largeResults.Take( maxCandidates ) );

            if ( merged.Count < maxCandidates )
                merged.AddRange( smallResults.Take( maxCandidates - merged.Count ) );

            if ( merged.Count < maxCandidates )
                merged.AddRange( overflowResults.Take( maxCandidates - merged.Count ) );

            return merged;
        }

        private static void CollectNonEmptyFiles(
            string directory,
            System.IO.EnumerationOptions options,
            List<string> largeResults,
            List<string> smallResults,
            List<string> overflowResults,
            int maxCandidates )
        {
            const long LargeFileThresholdBytes = 65536;
            int collectedInDir = 0;

            try
            {
                foreach ( string filePath in Directory.EnumerateFiles( directory, "*", options ) )
                {
                    try
                    {
                        var info = new System.IO.FileInfo( filePath );

                        if ( info.Length <= 0 )
                            continue;

                        if ( collectedInDir < ReadCandidatePerDirectoryCap )
                        {
                            if ( info.Length >= LargeFileThresholdBytes )
                                largeResults.Add( filePath );
                            else
                                smallResults.Add( filePath );

                            collectedInDir++;
                        }
                        else if ( overflowResults.Count < maxCandidates )
                        {
                            overflowResults.Add( filePath );
                        }

                        if ( largeResults.Count >= maxCandidates )
                            return;
                    }
                    catch
                    {
                    }
                }
            }
            catch
            {
            }
        }

        private void tmrIdle_Tick( object sender, EventArgs e )
        {
            // Get the system uptime (wraps every ~49.7 days as uint)
            uint systemUptime = unchecked((uint)Environment.TickCount);
            uint LastInputTicks = 0;
            uint IdleTicks = 0;

            NativeMethods.LASTINPUTINFO LastInputInfo = new NativeMethods.LASTINPUTINFO();
            LastInputInfo.cbSize = (uint)Marshal.SizeOf( LastInputInfo );
            LastInputInfo.dwTime = 0;

            if ( NativeMethods.GetLastInputInfo( ref LastInputInfo ) )
            {
                LastInputTicks = LastInputInfo.dwTime;
                IdleTicks = unchecked(systemUptime - LastInputTicks);
            }

            _idleTime = IdleTicks / 1000;

            bool shouldPauseWriting = chkTurnOffWhenUserInactiveWriting.Checked && _disableWritingAfter > 0 && _idleTime >= _disableWritingAfter;
            bool shouldPauseReading = chkTurnOffWhenUserInactiveReading.Checked && _disableReadingAfter > 0 && _idleTime >= _disableReadingAfter;

            if ( shouldPauseWriting != _userInactiveWriting || shouldPauseReading != _userInactiveReading )
            {
                _userInactiveWriting = shouldPauseWriting;
                _userInactiveReading = shouldPauseReading;
                InitialiseTimers( this.WritingEnabled, runImmediately: !shouldPauseWriting || !shouldPauseReading );
            }
        }

        #endregion

        #region Drive manage

        private void dgDrives_CellMouseDoubleClick( object sender, DataGridViewCellMouseEventArgs e )
        {
            if ( e.ColumnIndex < 0 || e.RowIndex < 0 || e.ColumnIndex > dgDrives.Columns.Count || e.RowIndex > dgDrives.Rows.Count )
                return;

            ProcessDialogKey( Keys.F3 );
        }

        private void dgDrives_KeyDown( object sender, KeyEventArgs e )
        {
            if ( e.KeyCode == Keys.Enter || e.KeyCode == Keys.Return )
            {
                e.Handled = true;
                ProcessDialogKey( Keys.F3 );
            }
        }

        private void dgDrives_SelectionChanged( object sender, EventArgs e )
        {
            if ( dgDrives.SelectedRows.Count == 0 )
            {
            }
            else
            {
                DataGridViewRow row = dgDrives.SelectedRows[0];
                row.DefaultCellStyle.SelectionForeColor = GetDriveRowColor( row );
            }

            SetDrivesEditMode();
        }

        private void dgDrives_RowsAdded( object sender, DataGridViewRowsAddedEventArgs e )
        {
            foreach ( DataGridViewRow row in dgDrives.Rows )
                row.DefaultCellStyle.ForeColor = GetDriveRowColor( row );
        }

        private void dgConnectedDrives_SelectionChanged( object sender, EventArgs e )
        {
            btnDriveNewMulti.Enabled = dgConnectedDrives.SelectedRows.Count > 0;
        }

        private void btnDriveNew_Click( object sender, EventArgs e )
        {
            ManageDrivesNew();
        }

        private void btnDriveNewMulti_Click( object sender, EventArgs e )
        {
            ManageDrivesNewMulti();
        }

        private void btnDriveEdit_Click( object sender, EventArgs e )
        {
            ManageDrivesEdit();
        }

        private void btnDriveEdit_ButtonClick( object sender, EventArgs e )
        {
            ManageDrivesEdit();
        }

        private void btnDriveDelete_Click( object sender, EventArgs e )
        {
            ManageDrivesDelete();
        }

        private void btnDriveVolumeNamesEdit_Click( object sender, EventArgs e )
        {
            ManageVolumeNamesEdit();
        }

        #endregion

        #region System

        private void btnEngineStart_Click( object sender, EventArgs e )
        {
            SetEngineStatus( EngineStatus.Started );

            AppConfiguration.WritingEnabled = true;
            InitialiseTimers( this.WritingEnabled );
            LoadDrives();
        }

        private void btnEngineStop_Click( object sender, EventArgs e )
        {
            SetEngineStatus( EngineStatus.Stopped );

            AppConfiguration.WritingEnabled = false;
            InitialiseTimers( this.WritingEnabled );
            LoadDrives();
        }

        private void chkSystemAutoRun_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkSystemAutoRun.ContainsFocus )
                AppConfiguration.AutoRunOnStartup = chkSystemAutoRun.Checked;
        }

        private void chkSystemHideInTray_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkSystemHideInTray.ContainsFocus )
                AppConfiguration.HideInTray = chkSystemHideInTray.Checked;

            UpdateTraySettingsState();
        }

        private void chkMinimizeOnClose_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkMinimizeOnClose.ContainsFocus )
                AppConfiguration.MinimizeOnClose = chkMinimizeOnClose.Checked;
        }

        private void chkHideTrayIcon_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkHideTrayIcon.ContainsFocus )
                AppConfiguration.HideTrayIcon = chkHideTrayIcon.Checked;

            UpdateTrayIconVisibility();
        }

        private void chkStartMinimized_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkStartMinimized.ContainsFocus )
                AppConfiguration.StartMinimized = chkStartMinimized.Checked;
        }

        private void chkTurnOffWhenUserInactiveWriting_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkTurnOffWhenUserInactiveWriting.ContainsFocus )
                AppConfiguration.TurnOffWhenUserInactive = chkTurnOffWhenUserInactiveWriting.Checked;

            UpdateIdleMonitoringState();
        }

        private void chkTurnOffWhenUserInactiveReading_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkTurnOffWhenUserInactiveReading.ContainsFocus )
                AppConfiguration.TurnOffReadingWhenUserInactive = chkTurnOffWhenUserInactiveReading.Checked;

            UpdateIdleMonitoringState();
        }

        private void chkDeleteTextFile_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkDeleteTextFile.ContainsFocus )
                AppConfiguration.DeleteTextFile = chkDeleteTextFile.Checked;
        }

        private void chkIgnoreVolumeNames_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkIgnoreVolumeNames.ContainsFocus )
                AppConfiguration.IgnoreVolumeNames = chkIgnoreVolumeNames.Checked;
        }

        private void chkLogMessages_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkLogMessages.ContainsFocus )
                AppConfiguration.LogMessages = chkLogMessages.Checked;
        }

        private void numTimeAmountWriting_ValueChanged( object sender, EventArgs e )
        {
            if ( numTimeAmountWriting.ContainsFocus )
            {
                AppConfiguration.TurnOffWhenUserInactiveTimeInterval = (int)numTimeAmountWriting.Value;
            }

            string sTimeUnit = ( (ComboBoxItem)cboTimeUnitWriting.SelectedItem ).Value;
            int iTimeAmount = (int)numTimeAmountWriting.Value;

            // convert minutes/hours into seconds
            _disableWritingAfter = (uint)( sTimeUnit == "m" ? iTimeAmount : ( iTimeAmount * 60 ) ) * 60;

            if ( IdleMonitoringEnabled )
                InitialiseTimers( this.WritingEnabled, runImmediately: false );
        }

        private void cboTimeUnitWriting_SelectedIndexChanged( object sender, EventArgs e )
        {
            if ( cboTimeUnitWriting.ContainsFocus )
            {
                AppConfiguration.TurnOffWhenUserInactiveTimeUnit = ( (ComboBoxItem)cboTimeUnitWriting.SelectedItem ).Value;
            }

            numTimeAmountWriting_ValueChanged( null, null );
        }

        private void numTimeAmountReading_ValueChanged( object sender, EventArgs e )
        {
            if ( numTimeAmountReading.ContainsFocus )
                AppConfiguration.TurnOffReadingWhenUserInactiveTimeInterval = (int)numTimeAmountReading.Value;

            string sTimeUnit = ( (ComboBoxItem)cboTimeUnitReading.SelectedItem ).Value;
            int iTimeAmount = (int)numTimeAmountReading.Value;

            _disableReadingAfter = (uint)( sTimeUnit == "m" ? iTimeAmount : ( iTimeAmount * 60 ) ) * 60;

            if ( IdleMonitoringEnabled )
                InitialiseTimers( this.WritingEnabled, runImmediately: false );
        }

        private void cboTimeUnitReading_SelectedIndexChanged( object sender, EventArgs e )
        {
            if ( cboTimeUnitReading.ContainsFocus )
                AppConfiguration.TurnOffReadingWhenUserInactiveTimeUnit = ( (ComboBoxItem)cboTimeUnitReading.SelectedItem ).Value;

            numTimeAmountReading_ValueChanged( null, null );
        }

        private void chkDelayWriteOnResume_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkDelayWriteOnResume.ContainsFocus )
                AppConfiguration.DelayWriteOnSystemResume = chkDelayWriteOnResume.Checked;
        }

        private void chkShowCountdownTimer_CheckedChanged( object sender, EventArgs e )
        {
            if ( chkShowCountdownTimer.ContainsFocus )
                AppConfiguration.ShowCountdownTimer = chkShowCountdownTimer.Checked;

            ApplyCountdownTimerVisibility();
        }

        #endregion

        #region Windows

        private void DeviceInsertedEvent( object sender, EventArrivedEventArgs e )
        {
            try
            {
                InvokeGUIThread( () =>
                {
                    _readableFileCache.Clear();
                    InitialiseTimers( this.WritingEnabled );
                    LoadDrives( SelectedDriveID );
                } );
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
            }
        }

        void DeviceRemovedEvent( object sender, EventArrivedEventArgs e )
        {
            try
            {
                InvokeGUIThread( () =>
                {
                    _readableFileCache.Clear();
                    InitialiseTimers( this.WritingEnabled );
                    LoadDrives( SelectedDriveID );
                } );
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
            }
        }

        private void OnPowerChange( object s, PowerModeChangedEventArgs e )
        {
            switch ( e.Mode )
            {
                case PowerModes.Resume:
                    _backgroundWorkPaused = false;

                    if ( _restoreTimersAfterPause && this.WritingEnabled )
                        InitialiseTimers( this.WritingEnabled );
                    else
                    {
                        foreach ( var timer in _timers.Values )
                            timer.Enabled = false;
                    }

                    tmrIdle.Enabled = IdleMonitoringEnabled;
                    _restoreTimersAfterPause = false;

                    if ( AppConfiguration.DelayWriteOnSystemResume )
                        _resumedFromSleep = DateTime.Now;
                    break;
                case PowerModes.Suspend:
                    PauseBackgroundWork( true );
                    break;
            }
        }

        private void OnSessionEnding( object sender, SessionEndingEventArgs e )
        {
            PauseBackgroundWork( false );
        }

        #endregion

        #endregion

        #region Methods

        #region Data

        private void LoadDrives()
        {
            LoadDrives( -1 );
        }

        private void LoadDrives( int iID )
        {
            Database.DatabaseManager.FillDrives( dgDrives, x => IsDriveOperationEnabled( x ) );
            Helpers.SelectRowByValue( dgDrives, DrivesID.Index, iID.ToString() );

            if ( dgDrives.SelectedRows.Count == 0 && dgDrives.Rows.Count > 0 )
                dgDrives.Rows[0].Selected = true;

            SetDrivesEditMode();
            ApplyCountdownTimerVisibility();
        }

        private async Task LoadConnectedDrivesAsync()
        {
            try
            {
                var rows = await Task.Run( () =>
                {
                    var drives = System.IO.DriveInfo.GetDrives().Where( x => x.IsReady ).ToList();

                    return ( from d in drives
                             where
                             ( d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable )
                             &&
                             ( d.DriveFormat == "NTFS" || d.DriveFormat == "FAT32" || d.DriveFormat == "exFAT" )
                             orderby d.RootDirectory.FullName ascending
                             select new
                             {
                                 Drive = d.RootDirectory == null ? string.Empty : d.RootDirectory.FullName,
                                 VolumeName = d.VolumeLabel,
                                 TotalSize = d.TotalSize,
                                 FreeSpace = d.TotalFreeSpace,
                                 d.DriveType
                             } ).ToList();
                } );

                if ( IsDisposed )
                    return;

                dgConnectedDrives.DataSource = Helpers.LINQToDataTable( rows );

                if ( !_connectedGridInitialFitDone )
                {
                    FitFlexColumnToGrid( dgConnectedDrives, InfoVolumeName );
                    _connectedGridInitialFitDone = true;
                }
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
                MessageBox.Show( exc.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1 );
            }
        }

        #endregion

        #region Other

        private void FillSettings()
        {
            chkSystemAutoRun.Checked = AppConfiguration.AutoRunOnStartup;
            chkSystemHideInTray.Checked = AppConfiguration.HideInTray;
            chkHideTrayIcon.Checked = AppConfiguration.HideTrayIcon;
            chkMinimizeOnClose.Checked = AppConfiguration.MinimizeOnClose;
            numTimeAmountWriting.Value = AppConfiguration.TurnOffWhenUserInactiveTimeInterval;
            Helpers.SelectItemValue( cboTimeUnitWriting, AppConfiguration.TurnOffWhenUserInactiveTimeUnit );
            numTimeAmountReading.Value = AppConfiguration.TurnOffReadingWhenUserInactiveTimeInterval;
            Helpers.SelectItemValue( cboTimeUnitReading, AppConfiguration.TurnOffReadingWhenUserInactiveTimeUnit );
            chkTurnOffWhenUserInactiveWriting.Checked = AppConfiguration.TurnOffWhenUserInactive;
            chkTurnOffWhenUserInactiveReading.Checked = AppConfiguration.TurnOffReadingWhenUserInactive;
            chkDeleteTextFile.Checked = AppConfiguration.DeleteTextFile;
            chkIgnoreVolumeNames.Checked = AppConfiguration.IgnoreVolumeNames;
            chkLogMessages.Checked = AppConfiguration.LogMessages;
            chkStartMinimized.Checked = AppConfiguration.StartMinimized;
            chkDelayWriteOnResume.Checked = AppConfiguration.DelayWriteOnSystemResume;
            chkShowCountdownTimer.Checked = AppConfiguration.ShowCountdownTimer;

            SetEngineStatus( this.WritingEnabled ? EngineStatus.Started : EngineStatus.Stopped );

            UpdateIdleMonitoringState();
            UpdateTraySettingsState();
            ApplyCountdownTimerVisibility();
        }

        private void UpdateIdleMonitoringState()
        {
            bool enabled = IdleMonitoringEnabled;

            tmrIdle.Enabled = enabled;
            numTimeAmountWriting.Enabled = cboTimeUnitWriting.Enabled = chkTurnOffWhenUserInactiveWriting.Checked;
            numTimeAmountReading.Enabled = cboTimeUnitReading.Enabled = chkTurnOffWhenUserInactiveReading.Checked;

            if ( !enabled )
            {
                _userInactiveWriting = false;
                _userInactiveReading = false;
            }

            if ( IsHandleCreated )
                InitialiseTimers( this.WritingEnabled, runImmediately: false );
        }

        private void SetEngineStatus( EngineStatus status )
        {
            btnEngineStart.Visible = status == EngineStatus.Stopped;
            btnEngineStop.Visible = lblStatus.Visible = status == EngineStatus.Started;
        }

        private void SetMinimizeMode()
        {
            if ( !_restoringFromTray && this.WindowState == FormWindowState.Minimized && chkSystemHideInTray.Checked == true )
            {
                UpdateTrayIconVisibility();
                ntfTray.BalloonTipText = "KeepAliveHD";
                ntfTray.Text = "KeepAliveHD";
                this.ShowInTaskbar = false;
                this.Hide();
                _startHiddenInTray = false;
            }
        }

        private void ShowMainWindow()
        {
            if ( IsDisposed )
                return;

            if ( InvokeRequired )
            {
                BeginInvoke( new Action( ShowMainWindow ) );
                return;
            }

            _restoringFromTray = true;

            try
            {
                _startHiddenInTray = false;
                ntfTray.Visible = false;
                ShowInTaskbar = true;
                WindowState = FormWindowState.Normal;
                Show();
                Visible = true;
                NativeMethods.ShowWindow( Handle, NativeMethods.SW_RESTORE );
                NativeMethods.ShowWindow( Handle, NativeMethods.SW_SHOWNORMAL );
                BringToFront();
                Activate();
                NativeMethods.SetForegroundWindow( Handle );
            }
            finally
            {
                BeginInvoke( new Action( () =>
                {
                    _restoringFromTray = false;
                    BringToFront();
                    Activate();
                    NativeMethods.SetForegroundWindow( Handle );
                } ) );
            }
        }

        private void ShowTrayIconOnly()
        {
            if ( IsDisposed )
                return;

            if ( InvokeRequired )
            {
                BeginInvoke( new Action( ShowTrayIconOnly ) );
                return;
            }

            ntfTray.BalloonTipText = "KeepAliveHD";
            ntfTray.Text = "KeepAliveHD";
            ntfTray.Visible = true;
        }

        private bool IsHiddenWithTrayIconSuppressed
        {
            get
            {
                return chkSystemHideInTray.Checked
                    && chkHideTrayIcon.Checked
                    && WindowState == FormWindowState.Minimized
                    && !Visible;
            }
        }

        private void UpdateTraySettingsState()
        {
            chkHideTrayIcon.Enabled = chkSystemHideInTray.Checked;

            if ( !chkSystemHideInTray.Checked )
                ntfTray.Visible = false;
            else if ( WindowState == FormWindowState.Minimized && !Visible )
                UpdateTrayIconVisibility();
        }

        private void UpdateTrayIconVisibility()
        {
            ntfTray.Visible = chkSystemHideInTray.Checked && !chkHideTrayIcon.Checked;
        }

        private void RefreshDriveStatus()
        {
            if ( !IsHandleCreated || IsDisposed )
                return;

            LoadDrives( SelectedDriveID );
        }

        private static void WriteKeepAliveFile( string fileName, bool safeWriting )
        {
            string text = "This file was generated by KeepAliveHD application on " + DateTime.Now.ToString();
            byte[] data = Encoding.ASCII.GetBytes( text );

            if ( safeWriting )
            {
                using ( var stream = new FileStream(
                    fileName,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.Read,
                    4096,
                    FileOptions.WriteThrough ) )
                {
                    stream.Write( data, 0, data.Length );
                    stream.Flush( true );
                }

                return;
            }

            using ( var writer = new StreamWriter( fileName, false, Encoding.ASCII ) )
            {
                writer.Write( text );
            }
        }

        private void UpdateTrayStatusIcon( bool enabled )
        {
            if ( !enabled )
            {
                ntfTray.Icon = Properties.Resources.tray_normal;
                return;
            }

            var activeDriveInfoList = Database.DatabaseManager.GetAll()
                .Where( x => IsDriveOperationEnabled( x, enabled ) )
                .ToList();

            if ( activeDriveInfoList.Count == 0 )
                ntfTray.Icon = Properties.Resources.tray_normal;
            else if ( activeDriveInfoList.All( x => x.Status == 1 && x.Connected ) )
                ntfTray.Icon = Properties.Resources.tray_good;
            else if ( activeDriveInfoList.All( x => x.Connected == false ) )
                ntfTray.Icon = Properties.Resources.tray_disabled;
            else
                ntfTray.Icon = Properties.Resources.tray_partial;
        }

        private void LogDriveOperationError( Database.DriveInfo driveInfo, string drivePath, Exception exc )
        {
            string operation = driveInfo.Operation == "r" ? "read" : "write";
            string targetPath = driveInfo.Operation == "r" ? drivePath : Helpers.GetKeepAliveFilePath( drivePath );

            LogManager.Write( "Drive '{0}' {1} failed for '{2}': {3}", drivePath, operation, targetPath, exc.Message );
        }

        private bool IsDriveOperationEnabled( Database.DriveInfo driveInfo )
        {
            return IsDriveOperationEnabled( driveInfo, this.WritingEnabled );
        }

        private bool IsDriveOperationEnabled( Database.DriveInfo driveInfo, bool engineEnabled )
        {
            if ( driveInfo == null || !engineEnabled || driveInfo.Status != 1 )
                return false;

            if ( driveInfo.Operation == "r" )
                return !_userInactiveReading;

            return !_userInactiveWriting;
        }

        private static bool IsDriveAvailable( string drivePath, List<string> expectedVolumeNames, bool ignoreVolumeNames )
        {
            if ( string.IsNullOrEmpty( drivePath ) )
                return false;

            if ( !Directory.Exists( drivePath ) )
                return false;

            if ( ignoreVolumeNames )
                return true;

            try
            {
                string volumeName = Helpers.GetVolumeIdentity( drivePath );
                return expectedVolumeNames != null && expectedVolumeNames.Contains( volumeName );
            }
            catch ( Exception exc )
            {
                LogManager.Write( "Failed to verify online status for '{0}': {1}", drivePath, exc.Message );
                return false;
            }
        }

        private Color GetDriveRowColor( DataGridViewRow row )
        {
            if ( row == null || row.Cells[DriveStatus.Index].Value == null )
                return Color.Black;

            if ( row.Cells[DriveStatus.Index].Value.ToString() == "0" )
                return Color.Black;

            string drive = Convert.ToString( row.Cells[DrivesLetter.Index].Value );
            var driveInfo = Database.DatabaseManager.GetByDrive( drive );

            return driveInfo != null && IsDriveOperationEnabled( driveInfo ) ? Color.Green : Color.Blue;
        }

        private void ApplyCountdownTimerVisibility()
        {
            bool visible = chkShowCountdownTimer.Checked;
            bool visibilityChanged = DrivesNextRunText.Visible != visible;

            DrivesNextRunText.Visible = visible;

            _countdownTimer.Enabled = visible;

            if ( visibilityChanged )
                FitFlexColumnToGrid( dgDrives, DrivesVolumeName );

            if ( visible )
                RefreshDriveCountdowns();
        }

        private void ConfigureDataGridViews()
        {
            ConfigureGridColumns(
                dgDrives,
                DrivesVolumeName,
                ( DrivesLetter, 75, 55 ),
                ( DrivesVolumeName, 150, 80 ),
                ( DrivesWriteTimeText, 120, 75 ),
                ( DrivesNextRunText, 80, 65 ),
                ( DriveStatusText, 90, 70 ) );

            ConfigureGridColumns(
                dgConnectedDrives,
                InfoVolumeName,
                ( InfoDrive, 65, 50 ),
                ( InfoVolumeName, 215, 80 ),
                ( InfoTotalSize, 80, 60 ),
                ( InfoFreeSpace, 80, 60 ),
                ( InfoType, 75, 55 ) );
        }

        private void ConfigureGridColumns(
            DataGridView grid,
            DataGridViewColumn flexColumn,
            params (DataGridViewColumn Column, int Width, int MinWidth)[] columnSpecs )
        {
            if ( grid == null )
                return;

            // Enable DoubleBuffered via reflection to eliminate 1s countdown cell flicker
            typeof( DataGridView )
                .GetProperty( "DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic )
                ?.SetValue( grid, true, null );

            grid.ScrollBars = ScrollBars.Both;
            grid.AllowUserToResizeColumns = true;

            foreach ( var spec in columnSpecs )
            {
                spec.Column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                spec.Column.Resizable = DataGridViewTriState.True;
                spec.Column.MinimumWidth = spec.MinWidth;
                spec.Column.Width = spec.Width;
            }

            _lastGridClientWidths[grid] = grid.ClientSize.Width;

            grid.SizeChanged += ( s, e ) =>
            {
                int previousWidth = _lastGridClientWidths.TryGetValue( grid, out int storedWidth )
                    ? storedWidth
                    : grid.ClientSize.Width;
                int currentWidth = grid.ClientSize.Width;
                _lastGridClientWidths[grid] = currentWidth;

                int delta = currentWidth - previousWidth;

                if ( delta == 0 || flexColumn == null || !flexColumn.Visible )
                    return;

                int totalVisibleWidthBefore = GetVisibleColumnsTotalWidth( grid );

                if ( totalVisibleWidthBefore <= previousWidth + 4 || delta > 0 )
                {
                    int targetTotal = Math.Max( 0, currentWidth - 2 );
                    int otherColumnsWidth = GetVisibleColumnsTotalWidth( grid ) - flexColumn.Width;
                    int desiredFlexWidth = targetTotal - otherColumnsWidth;

                    if ( delta < 0 )
                        flexColumn.Width = Math.Max( flexColumn.MinimumWidth, Math.Min( flexColumn.Width, desiredFlexWidth ) );
                    else if ( desiredFlexWidth > flexColumn.Width )
                        flexColumn.Width = desiredFlexWidth;
                }
            };
        }

        private static void FitFlexColumnToGrid( DataGridView grid, DataGridViewColumn flexColumn )
        {
            if ( grid == null || flexColumn == null || !flexColumn.Visible )
                return;

            int availableWidth = grid.ClientSize.Width - 2;

            if ( availableWidth <= 0 )
                return;

            int otherColumnsWidth = GetVisibleColumnsTotalWidth( grid ) - flexColumn.Width;
            flexColumn.Width = Math.Max( flexColumn.MinimumWidth, availableWidth - otherColumnsWidth );
        }

        private static int GetVisibleColumnsTotalWidth( DataGridView grid )
        {
            int total = 0;

            foreach ( DataGridViewColumn col in grid.Columns )
            {
                if ( col.Visible )
                    total += col.Width;
            }

            return total;
        }

        private void ScheduleNextRun( Timer timer, Database.DriveInfo driveInfo )
        {
            if ( driveInfo == null )
                return;

            if ( timer == null )
            {
                driveInfo.NextRunAt = null;
                return;
            }

            driveInfo.NextRunAt = DateTime.Now.AddMilliseconds( timer.Interval );
        }

        private void CountdownTimer_Tick( object sender, EventArgs e )
        {
            RefreshDriveCountdowns();
        }

        private void RefreshDriveCountdowns()
        {
            if ( IsDisposed || !IsHandleCreated || dgDrives.Rows.Count == 0 )
                return;

            DateTime now = DateTime.Now;
            int nextRunColumnIndex = DrivesNextRunText.Index;

            foreach ( DataGridViewRow row in dgDrives.Rows )
            {
                string drive = Convert.ToString( row.Cells[DrivesLetter.Index].Value );
                var driveInfo = Database.DatabaseManager.GetByDrive( drive );

                if ( driveInfo != null )
                    row.Cells[nextRunColumnIndex].Value = Database.DatabaseManager.GetNextRunText( driveInfo, IsDriveOperationEnabled( driveInfo ), now );
            }
        }

        private void PauseBackgroundWork( bool rememberTimerState )
        {
            if ( rememberTimerState )
                _restoreTimersAfterPause = _timersEnabled;
            else
                _restoreTimersAfterPause = false;

            _backgroundWorkPaused = true;
            tmrIdle.Enabled = false;

            foreach ( var timer in _timers.Values )
                timer.Enabled = false;

            foreach ( var driveInfo in Database.DatabaseManager.GetAll() )
                driveInfo.NextRunAt = null;
        }

        private static void OpenWithShell( string target )
        {
            Process.Start( new ProcessStartInfo
            {
                FileName = target,
                UseShellExecute = true
            } );
        }

        private void SetDrivesEditMode()
        {
            btnDriveEdit.Enabled = dgDrives.SelectedRows.Count == 1; // enable edit only when one drive is selected
            btnDriveDelete.Enabled = dgDrives.SelectedRows.Count > 0;
        }

        /// <summary>
        /// The controls of the Windows Form applications can only be modified on the GUI thread. This method grants access to the GUI thread.
        /// </summary>
        /// <param name="action"></param>
        private void InvokeGUIThread( Action action )
        {
            if ( IsDisposed || !IsHandleCreated )
                return;

            if ( InvokeRequired )
                this.BeginInvoke( action );
            else
                action();
        }

        private void dgConnectedDrives_CellFormatting( object sender, DataGridViewCellFormattingEventArgs e )
        {
            if ( e.RowIndex < 0 )
                return;

            if ( e.ColumnIndex != InfoTotalSize.Index && e.ColumnIndex != InfoFreeSpace.Index )
                return;

            if ( e.Value == null || e.Value == DBNull.Value )
                return;

            try
            {
                e.Value = Helpers.ToFileSize( Convert.ToInt64( e.Value ) );
                e.FormattingApplied = true;
            }
            catch ( Exception exc )
            {
                LogManager.Write( "Failed to format disk size: " + exc.Message );
            }
        }

        protected override void WndProc( ref Message m )
        {
            if ( m.Msg == NativeMethods.WM_SHOWME )
            {
                if ( IsHiddenWithTrayIconSuppressed )
                    ShowTrayIconOnly();
                else
                    ShowMainWindow();

                return;
            }

            base.WndProc( ref m );
        }

        #endregion

        #region Editing

        #region Drives

        private void ManageDrivesNew()
        {
            try
            {
                using ( var form = new DriveSettings( 0 ) )
                {
                    if ( form.ShowDialog() == DialogResult.OK )
                    {
                        InitialiseTimers( this.WritingEnabled );
                        LoadDrives( form.DriveInfoID );
                    }
                }
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
                MessageBox.Show( exc.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1 );
            }
        }

        private void ManageDrivesNewMulti()
        {
            try
            {
                if ( dgConnectedDrives.SelectedRows.Count > 0 )
                {
                    List<string> drives = new List<string>();

                    foreach ( DataGridViewRow row in dgConnectedDrives.SelectedRows )
                    {
                        drives.Add( Convert.ToString( row.Cells[InfoDrive.Name].Value ) );
                    }

                    using ( var form = new DriveSettingsMulti( drives ) )
                    {
                        if ( form.ShowDialog() == DialogResult.OK )
                        {
                            InitialiseTimers( this.WritingEnabled );
                            LoadDrives( form.DriveInfoID );
                        }
                    }
                }
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
                MessageBox.Show( exc.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1 );
            }
        }

        private void ManageDrivesEdit()
        {
            try
            {
                if ( dgDrives.SelectedRows.Count == 1 )
                {
                    int id = SelectedDriveID;

                    using ( var form = new DriveSettings( id ) )
                    {
                        if ( form.ShowDialog() == DialogResult.OK )
                        {
                            _readableFileCache.Clear();
                            InitialiseTimers( this.WritingEnabled );
                            LoadDrives( form.DriveInfoID );
                        }
                    }
                }
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
                MessageBox.Show( exc.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1 );
            }
        }

        private void ManageDrivesDelete()
        {
            try
            {
                if ( dgDrives.SelectedRows.Count > 0 )
                {
                    if ( MessageBox.Show( "Are you sure you want to remove the selected drive(s)?", "Confirm remove", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button1 ) == DialogResult.Yes )
                    {
                        List<int> driveIDs = new List<int>();
                        List<string> driveNames = new List<string>();

                        foreach ( DataGridViewRow row in dgDrives.SelectedRows )
                        {
                            driveIDs.Add( Convert.ToInt32( row.Cells[DrivesID.Index].Value.ToString().Trim() ) );
                            driveNames.Add( row.Cells[DrivesLetter.Index].Value.ToString().Trim() );
                        }

                        if ( Database.DatabaseManager.Delete( driveIDs.ToArray() ) )
                        {
                            foreach ( string driveName in driveNames )
                                _readableFileCache.TryRemove( Helpers.NormalizeDrivePath( driveName ), out _ );

                            RemoveTimer( driveNames.ToArray() );
                            InitialiseTimers( this.WritingEnabled );
                            LoadDrives();
                        }
                    }
                }
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
                MessageBox.Show( exc.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1 );
            }
        }

        #endregion

        #region VolumeNames

        private void ManageVolumeNamesEdit()
        {
            try
            {
                if ( dgDrives.SelectedRows.Count > 0 )
                {
                    int id = SelectedDriveID;

                    using ( var form = new VolumeNames( id ) )
                    {
                        if ( form.ShowDialog() == DialogResult.OK )
                        {
                            InitialiseTimers( this.WritingEnabled );
                            LoadDrives( id );
                        }
                    }
                }
            }
            catch ( Exception exc )
            {
                LogManager.Write( exc.Message );
                MessageBox.Show( exc.Message, "Error", MessageBoxButtons.OK, MessageBoxIcon.Error, MessageBoxDefaultButton.Button1 );
            }
        }

        #endregion

        #endregion

        #region Keys

        protected override bool ProcessDialogKey( Keys keyData )
        {
            if ( keyData == Keys.Escape )
            {
                this.WindowState = FormWindowState.Minimized;
                SetMinimizeMode();
            }
            else if ( dgDrives.ContainsFocus && dgDrives.SelectedRows.Count > 0 && keyData == Keys.F3 )
            {
                ManageDrivesEdit();
            }
            else if ( dgDrives.ContainsFocus && dgDrives.SelectedRows.Count > 0 && keyData == Keys.Delete )
            {
                ManageDrivesDelete();
            }

            return base.ProcessDialogKey( keyData );
        }

        #endregion

        #endregion

        #region Properties

        private int SelectedDriveID
        {
            get
            {
                if ( dgDrives.SelectedRows.Count == 0 )
                    return 0;

                return Convert.ToInt32( dgDrives.SelectedRows[0].Cells[DrivesID.Index].Value.ToString() );
            }
        }

        private bool IdleMonitoringEnabled
        {
            get
            {
                return chkTurnOffWhenUserInactiveWriting.Checked || chkTurnOffWhenUserInactiveReading.Checked;
            }
        }

        private bool WritingEnabled
        {
            get
            {
                return AppConfiguration.WritingEnabled;
            }
        }

        #endregion
    }
}