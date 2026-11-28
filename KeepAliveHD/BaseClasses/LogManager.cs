#region Using Directives
using System;
using System.IO;
using System.Text;
#endregion

namespace KeepAliveHD.BaseClasses
{
    public class LogManager
    {
        #region Members

        private static readonly object _syncLock = new object();

        public static string LogFullPath = string.Empty;

        #endregion

        #region Methods

        public static void Create( string logFileName )
        {
            lock ( _syncLock )
            {
                LogFullPath = Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.ApplicationData ), "KeepAliveHD", "Logs", logFileName );
                EnsureLogFileExists( LogFullPath );
            }
        }

        public static void Write( string message, params object[] args )
        {
            if ( !AppConfiguration.LogMessages )
                return;

            try
            {
                string formattedMessage = ( args != null && args.Length > 0 )
                    ? string.Format( message, args )
                    : message;

                lock ( _syncLock )
                {
                    string dailyLogPath = Path.Combine(
                        Environment.GetFolderPath( Environment.SpecialFolder.ApplicationData ),
                        "KeepAliveHD",
                        "Logs",
                        string.Format( "log_{0}.txt", DateTime.Today.ToString( "yyyy-MM-dd" ) ) );

                    if ( string.IsNullOrEmpty( LogFullPath ) || !string.Equals( LogFullPath, dailyLogPath, StringComparison.OrdinalIgnoreCase ) )
                    {
                        LogFullPath = dailyLogPath;
                    }

                    EnsureLogFileExists( LogFullPath );

                    using ( StreamWriter writer = new StreamWriter( LogFullPath, true, Encoding.UTF8 ) )
                    {
                        writer.WriteLine( string.Format( "{0} - {1}", DateTime.Now.ToString( "dd.MM.yyyy HH:mm:ss" ), formattedMessage ) );
                    }
                }
            }
            catch
            {
            }
        }

        private static void EnsureLogFileExists( string path )
        {
            string directory = Path.GetDirectoryName( path );

            if ( !string.IsNullOrEmpty( directory ) && !Directory.Exists( directory ) )
                Directory.CreateDirectory( directory );

            if ( !File.Exists( path ) )
            {
                using ( StreamWriter writer = new StreamWriter( path, false, Encoding.UTF8 ) )
                {
                }
            }
        }

        #endregion
    }
}