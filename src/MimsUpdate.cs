using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

// ============================================================
//  MIMS Update Tool  —  .NET Framework 4.0 / C# 5.0
//  Build:  csc /target:winexe /out:"D:\MIMS Auto\MIMS-Update.exe" ...
//  Output: D:\MIMS Auto\MIMS-Update.exe
// ============================================================

namespace MimsUpdateTool
{
    // --------------------------------------------------------
    //  ServerTarget
    // --------------------------------------------------------
    internal class ServerTarget
    {
        public string Server;
        public string DestPath;
    }

    // --------------------------------------------------------
    //  AppConfig
    // --------------------------------------------------------
    internal class AppConfig
    {
        public string BakFile        = @"C:\Users\jasph\Downloads\OneDrive_1_4-1-2026\MCMIMS.bak";
        public string UdlFile        = @"D:\MIMS Auto\MCMIMS.UDL";
        public string MimsSourceDir  = @"C:\Program Files (x86)\Global Health\MasterCareEMR\MIMS";
        public string LogDir         = @"D:\MIMS Auto\Logs";
        public string RemoteUsername = @"mcconnect\gh-helpdesk";
        public string RemotePassword = "";
        public List<ServerTarget> Targets = new List<ServerTarget>();

        public static string IniPath()
        {
            string exe = System.Reflection.Assembly.GetExecutingAssembly().Location;
            return Path.Combine(Path.GetDirectoryName(exe), "config.ini");
        }

        public void Load()
        {
            string path = IniPath();
            if (!File.Exists(path)) return;
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";")) continue;
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();

                if      (key == "BakFile")       BakFile       = val;
                else if (key == "UdlFile")        UdlFile       = val;
                else if (key == "MimsSourceDir")  MimsSourceDir = val;
                else if (key == "LogDir")         LogDir        = val;
                else if (key == "RemoteUsername") RemoteUsername = val;
                else if (key == "RemotePassword") RemotePassword = val;
                else if (key == "Targets")
                {
                    Targets.Clear();
                    // Format: SERVER1|C:\path\to\MIMS;SERVER2|C:\other\path
                    foreach (string segment in val.Split(';'))
                    {
                        string seg = segment.Trim();
                        if (seg.Length == 0) continue;
                        int pipe = seg.IndexOf('|');
                        if (pipe < 0) continue;
                        string server   = seg.Substring(0, pipe).Trim();
                        string destPath = seg.Substring(pipe + 1).Trim();
                        if (server.Length > 0 && destPath.Length > 0)
                            Targets.Add(new ServerTarget { Server = server, DestPath = destPath });
                    }
                }
            }
        }

        public void Save()
        {
            string path = IniPath();
            var sb = new StringBuilder();
            sb.AppendLine("# MIMS Update Tool - config.ini");
            sb.AppendLine("# Auto-generated. Edit with care.");
            sb.AppendLine("BakFile="        + BakFile);
            sb.AppendLine("UdlFile="        + UdlFile);
            sb.AppendLine("MimsSourceDir="  + MimsSourceDir);
            sb.AppendLine("LogDir="         + LogDir);
            sb.AppendLine("RemoteUsername=" + RemoteUsername);
            sb.AppendLine("RemotePassword=" + RemotePassword);

            // Targets: server|path;server2|path2
            var parts = new List<string>();
            foreach (ServerTarget t in Targets)
                parts.Add(t.Server + "|" + t.DestPath);
            sb.AppendLine("Targets=" + string.Join(";", parts.ToArray()));

            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }
    }

    // --------------------------------------------------------
    //  UDL parser / connection info
    // --------------------------------------------------------
    internal class UdlInfo
    {
        public string DataSource     = "";
        public string InitialCatalog = "";
        public string UserId         = "";
        public string Password       = "";

        public static UdlInfo Parse(string udlPath)
        {
            string text;
            try   { text = File.ReadAllText(udlPath, Encoding.Unicode); }
            catch { text = File.ReadAllText(udlPath); }

            var info = new UdlInfo();
            foreach (string raw in text.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line == "[oledb]") continue;
                if (line.StartsWith(";")) continue;
                // Connection string line — split on ;
                foreach (string seg in line.Split(';'))
                {
                    int eq = seg.IndexOf('=');
                    if (eq < 0) continue;
                    string k = seg.Substring(0, eq).Trim().ToLower();
                    string v = seg.Substring(eq + 1).Trim();
                    if      (k == "data source"    || k == "server")   info.DataSource    = v;
                    else if (k == "initial catalog" || k == "database") info.InitialCatalog = v;
                    else if (k == "user id"        || k == "uid")      info.UserId        = v;
                    else if (k == "password"       || k == "pwd")      info.Password      = v;
                }
                if (info.DataSource.Length > 0) break;
            }
            return info;
        }

        public string BuildConnectionString(string database)
        {
            return "Server="             + DataSource    + ";"
                 + "Database="          + database      + ";"
                 + "User ID="           + UserId        + ";"
                 + "Password="          + Password      + ";"
                 + "Connection Timeout=30;"
                 + "Encrypt=False;";
        }

        public string SqlHostname()
        {
            int bs = DataSource.IndexOf('\\');
            return (bs >= 0 ? DataSource.Substring(0, bs) : DataSource).ToUpper();
        }
    }

    // --------------------------------------------------------
    //  Operations (static, no external libs)
    // --------------------------------------------------------
    internal static class MimsOps
    {
        public static string TestConnection(UdlInfo udl)
        {
            string cs = udl.BuildConnectionString("master");
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var cmd = new SqlCommand("SELECT @@VERSION", conn))
                {
                    string ver = (string)cmd.ExecuteScalar();
                    if (ver == null) return "(null)";
                    int nl = ver.IndexOf('\n');
                    return nl >= 0 ? ver.Substring(0, nl).Trim() : ver.Trim();
                }
            }
        }

        public static List<string> BackupPermissions(UdlInfo udl)
        {
            string sql =
                "SELECT stmt FROM (" +
                "    SELECT 'CREATE USER [' + p.name COLLATE DATABASE_DEFAULT + '] FOR LOGIN [' + ISNULL(sl.name, p.name) COLLATE DATABASE_DEFAULT + ']'" +
                "        + CASE WHEN p.default_schema_name IS NOT NULL" +
                "               THEN ' WITH DEFAULT_SCHEMA=[' + p.default_schema_name COLLATE DATABASE_DEFAULT + ']'" +
                "               ELSE '' END AS stmt, 1 AS s" +
                "    FROM sys.database_principals p" +
                "    LEFT JOIN sys.server_principals sl ON p.sid = sl.sid" +
                "    WHERE p.type IN ('S','U','G')" +
                "      AND p.name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys','public')" +
                "      AND p.is_fixed_role = 0 AND p.principal_id > 4" +
                "    UNION ALL" +
                "    SELECT 'EXEC sp_addrolemember N''' + r.name COLLATE DATABASE_DEFAULT + ''', N''' + u.name COLLATE DATABASE_DEFAULT + '''', 2" +
                "    FROM sys.database_role_members rm" +
                "    JOIN sys.database_principals r ON rm.role_principal_id = r.principal_id" +
                "    JOIN sys.database_principals u ON rm.member_principal_id = u.principal_id" +
                "    WHERE u.name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys') AND u.principal_id > 4" +
                "    UNION ALL" +
                "    SELECT CASE dp.state WHEN 'G' THEN 'GRANT ' WHEN 'D' THEN 'DENY '" +
                "                         WHEN 'R' THEN 'REVOKE ' ELSE '' END" +
                "        + dp.permission_name COLLATE DATABASE_DEFAULT + ' ON '" +
                "        + CASE dp.class WHEN 1" +
                "                        THEN QUOTENAME(OBJECT_SCHEMA_NAME(dp.major_id) COLLATE DATABASE_DEFAULT) + '.' + QUOTENAME(OBJECT_NAME(dp.major_id) COLLATE DATABASE_DEFAULT)" +
                "                        ELSE 'DATABASE::' END" +
                "        + ' TO [' + pr.name COLLATE DATABASE_DEFAULT + ']'" +
                "        + CASE dp.state WHEN 'W' THEN ' WITH GRANT OPTION' ELSE '' END, 3" +
                "    FROM sys.database_permissions dp" +
                "    JOIN sys.database_principals pr ON dp.grantee_principal_id = pr.principal_id" +
                "    WHERE dp.class IN (0,1)" +
                "      AND pr.name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys','public')" +
                "      AND pr.principal_id > 4 AND dp.permission_name NOT IN ('CONNECT')" +
                ") x ORDER BY s";

            var result = new List<string>();
            string cs = udl.BuildConnectionString(udl.InitialCatalog);
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                using (var cmd = new SqlCommand(sql, conn))
                using (var rdr = cmd.ExecuteReader())
                    while (rdr.Read())
                        if (!rdr.IsDBNull(0)) result.Add(rdr.GetString(0));
            }
            return result;
        }

        public static void RestoreDatabase(UdlInfo udl, string localBakPath, Action<string> log)
        {
            string dbName     = udl.InitialCatalog;
            string machineName = Environment.MachineName.ToUpper();
            string sqlHost    = udl.SqlHostname();

            // Always copy the .bak to C:\MIMS_Restore_Temp\ first.
            // The SQL Server service account cannot read from user profile folders
            // (e.g. Downloads, Desktop), but it can read from C:\ root subfolders.
            string tempFolder  = "C:\\MIMS_Restore_Temp";
            string serverBakPath = tempFolder + "\\MCMIMS.bak";

            if (machineName == sqlHost)
            {
                log("SQL Server is local — copying bak to temp folder: " + tempFolder);
                if (!Directory.Exists(tempFolder)) Directory.CreateDirectory(tempFolder);
                File.Copy(localBakPath, serverBakPath, true);
                log("Bak copied to: " + serverBakPath);
            }
            else
            {
                string uncDest = "\\\\" + sqlHost + "\\C$\\MIMS_Restore_Temp";
                log("SQL Server is remote (" + sqlHost + ") — copying bak via UNC: " + uncDest);
                if (!Directory.Exists(uncDest)) Directory.CreateDirectory(uncDest);
                File.Copy(localBakPath, Path.Combine(uncDest, "MCMIMS.bak"), true);
                log("Bak file copied to " + uncDest);
            }

            string csMaster = udl.BuildConnectionString("master");

            log("Running RESTORE FILELISTONLY...");
            var logicalData = new List<string>();
            var logicalLog  = new List<string>();
            using (var conn = new SqlConnection(csMaster))
            {
                conn.Open();
                string flSql = "RESTORE FILELISTONLY FROM DISK = N'" + serverBakPath + "'";
                using (var cmd = new SqlCommand(flSql, conn))
                using (var rdr = cmd.ExecuteReader())
                    while (rdr.Read())
                    {
                        string lname = rdr["LogicalName"].ToString();
                        string ftype = rdr["Type"].ToString().ToUpper();
                        if      (ftype == "D") logicalData.Add(lname);
                        else if (ftype == "L") logicalLog.Add(lname);
                    }
            }
            log("Logical data files: " + string.Join(", ", logicalData.ToArray()));
            log("Logical log files:  " + string.Join(", ", logicalLog.ToArray()));

            var physicalData = new List<string>();
            var physicalLog  = new List<string>();
            string defaultData = "";
            string defaultLog  = "";

            using (var conn = new SqlConnection(csMaster))
            {
                conn.Open();
                bool dbExists = false;
                using (var cmd = new SqlCommand(
                    "SELECT COUNT(*) FROM sys.databases WHERE name = N'" + dbName + "'", conn))
                    dbExists = ((int)cmd.ExecuteScalar()) > 0;

                if (dbExists)
                {
                    string fpSql =
                        "SELECT physical_name, type_desc FROM sys.master_files " +
                        "WHERE database_id = DB_ID(N'" + dbName + "') ORDER BY type_desc DESC, file_id";
                    using (var cmd = new SqlCommand(fpSql, conn))
                    using (var rdr = cmd.ExecuteReader())
                        while (rdr.Read())
                        {
                            string phys  = rdr["physical_name"].ToString();
                            string ttype = rdr["type_desc"].ToString().ToUpper();
                            if      (ttype == "ROWS") physicalData.Add(phys);
                            else if (ttype == "LOG")  physicalLog.Add(phys);
                        }
                    log("Current physical data files: " + string.Join(", ", physicalData.ToArray()));
                    log("Current physical log files:  " + string.Join(", ", physicalLog.ToArray()));
                }

                string defSql =
                    "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS NVARCHAR(512)), " +
                    "       CAST(SERVERPROPERTY('InstanceDefaultLogPath')  AS NVARCHAR(512))";
                using (var cmd = new SqlCommand(defSql, conn))
                using (var rdr = cmd.ExecuteReader())
                    if (rdr.Read())
                    {
                        if (!rdr.IsDBNull(0)) defaultData = rdr.GetString(0);
                        if (!rdr.IsDBNull(1)) defaultLog  = rdr.GetString(1);
                    }
            }

            var moveClauses = new List<string>();
            for (int i = 0; i < logicalData.Count; i++)
            {
                string physPath = (i < physicalData.Count)
                    ? physicalData[i]
                    : Path.Combine(defaultData, logicalData[i] + ".mdf");
                moveClauses.Add("MOVE N'" + logicalData[i] + "' TO N'" + physPath + "'");
            }
            for (int i = 0; i < logicalLog.Count; i++)
            {
                string physPath = (i < physicalLog.Count)
                    ? physicalLog[i]
                    : Path.Combine(defaultLog, logicalLog[i] + ".ldf");
                moveClauses.Add("MOVE N'" + logicalLog[i] + "' TO N'" + physPath + "'");
            }

            log("Setting database to SINGLE_USER...");
            using (var conn = new SqlConnection(csMaster))
            {
                conn.Open();
                try
                {
                    string suSql = "ALTER DATABASE [" + dbName + "] SET SINGLE_USER WITH ROLLBACK IMMEDIATE";
                    using (var cmd = new SqlCommand(suSql, conn))
                        cmd.ExecuteNonQuery();
                    log("Database set to SINGLE_USER.");
                }
                catch (Exception ex)
                {
                    log("SINGLE_USER warning (may not exist yet): " + ex.Message);
                }
            }

            string restoreSql =
                "RESTORE DATABASE [" + dbName + "] FROM DISK = N'" + serverBakPath + "' " +
                "WITH " + string.Join(", ", moveClauses.ToArray()) + ", " +
                "REPLACE, RECOVERY, STATS = 10";

            log("Executing RESTORE DATABASE...");
            log(restoreSql);

            using (var conn = new SqlConnection(csMaster))
            {
                conn.Open();
                using (var cmd = new SqlCommand(restoreSql, conn))
                {
                    cmd.CommandTimeout = 7200;
                    cmd.ExecuteNonQuery();
                }
            }
            log("RESTORE DATABASE completed.");
        }

        public static void RestorePermissions(UdlInfo udl, List<string> stmts, Action<string> log)
        {
            string cs     = udl.BuildConnectionString(udl.InitialCatalog);
            int    errors = 0;

            log("Running orphan-fix (sp_change_users_login Auto_Fix)...");
            try
            {
                using (var conn = new SqlConnection(cs))
                {
                    conn.Open();
                    string fixSql =
                        "DECLARE @name NVARCHAR(256); " +
                        "DECLARE cur CURSOR FOR " +
                        "    SELECT name FROM sys.database_principals " +
                        "    WHERE type IN ('S','U') AND principal_id > 4 " +
                        "      AND name NOT IN ('dbo','guest','INFORMATION_SCHEMA','sys','public'); " +
                        "OPEN cur; " +
                        "FETCH NEXT FROM cur INTO @name; " +
                        "WHILE @@FETCH_STATUS = 0 BEGIN " +
                        "    BEGIN TRY " +
                        "        EXEC sp_change_users_login 'Auto_Fix', @name; " +
                        "    END TRY " +
                        "    BEGIN CATCH " +
                        "    END CATCH; " +
                        "    FETCH NEXT FROM cur INTO @name; " +
                        "END; " +
                        "CLOSE cur; DEALLOCATE cur;";
                    using (var cmd = new SqlCommand(fixSql, conn))
                    {
                        cmd.CommandTimeout = 120;
                        cmd.ExecuteNonQuery();
                    }
                }
                log("Orphan-fix complete.");
            }
            catch (Exception ex)
            {
                log("Orphan-fix warning: " + ex.Message);
            }

            log("Re-applying " + stmts.Count + " permission statement(s)...");
            using (var conn = new SqlConnection(cs))
            {
                conn.Open();
                foreach (string stmt in stmts)
                {
                    try
                    {
                        using (var cmd = new SqlCommand(stmt, conn))
                        {
                            cmd.CommandTimeout = 30;
                            cmd.ExecuteNonQuery();
                        }
                    }
                    catch (Exception ex)
                    {
                        errors++;
                        log("  WARN: " + stmt + "  =>  " + ex.Message);
                    }
                }
            }

            if (errors > 0)
                log("Permissions restored with " + errors + " warning(s).");
            else
                log("All permissions restored successfully.");
        }

        // Convert local path to UNC admin share path for a given server
        // e.g. "C:\foo\bar" + server -> "\\server\C$\foo\bar"
        private static string ToUncPath(string server, string localPath)
        {
            if (localPath.Length >= 2 && localPath[1] == ':')
            {
                string drive = localPath[0] + "$";
                string rest  = localPath.Substring(2); // e.g. \foo\bar
                return "\\\\" + server + "\\" + drive + rest;
            }
            return "\\\\" + server + "\\" + localPath.TrimStart('\\');
        }

        private static void RunProcess(string fileName, string arguments, Action<string> log)
        {
            var psi = new ProcessStartInfo
            {
                FileName               = fileName,
                Arguments              = arguments,
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true
            };
            using (var proc = Process.Start(psi))
            {
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit();

                foreach (string ln in stdout.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    log("  " + ln);
                foreach (string ln in stderr.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    log("  STDERR: " + ln);

                log("  Exit code: " + proc.ExitCode);
            }
        }

        public static void CopyMimsFiles(
            string sourceDir,
            List<ServerTarget> targets,
            string username,
            string password,
            Action<string> log)
        {
            // Group targets by server name (case-insensitive)
            var byServer = new Dictionary<string, List<ServerTarget>>(StringComparer.OrdinalIgnoreCase);
            foreach (ServerTarget t in targets)
            {
                if (!byServer.ContainsKey(t.Server))
                    byServer[t.Server] = new List<ServerTarget>();
                byServer[t.Server].Add(t);
            }

            foreach (var kvp in byServer)
            {
                string server       = kvp.Key;
                List<ServerTarget> serverTargets = kvp.Value;

                try
                {
                    bool isLocal = server.Trim().ToLower() == "local";

                    if (isLocal)
                    {
                        log("  [Local] Copying directly (no network authentication needed).");
                    }
                    else
                    {
                        // net use \\server\C$ /user:username password
                        string netUseArgs = "\\\\" + server + "\\C$ /user:" + username + " " + password;
                        log("net use " + netUseArgs);
                        try
                        {
                            RunProcess("net", "use " + netUseArgs, log);
                        }
                        catch (Exception ex)
                        {
                            log("  net use failed: " + ex.Message);
                        }
                    }

                    // Copy to each destination path on this server
                    foreach (ServerTarget target in serverTargets)
                    {
                        log("  >> Copying to: " + (isLocal ? "local" : target.Server) + " -> " + target.DestPath);
                        string destPath = isLocal ? target.DestPath : ToUncPath(server, target.DestPath);
                        log("     Destination: " + destPath);

                        string roboArgs = "\"" + sourceDir + "\" \"" + destPath + "\" /E /R:2 /W:5 /NP /NDL /NFL";
                        log("  robocopy " + roboArgs);
                        try
                        {
                            var psi = new ProcessStartInfo
                            {
                                FileName               = "robocopy",
                                Arguments              = roboArgs,
                                UseShellExecute        = false,
                                RedirectStandardOutput = true,
                                RedirectStandardError  = true,
                                CreateNoWindow         = true
                            };
                            using (var proc = Process.Start(psi))
                            {
                                string stdout = proc.StandardOutput.ReadToEnd();
                                proc.WaitForExit();
                                int code = proc.ExitCode;

                                foreach (string ln in stdout.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                                    log("    " + ln);

                                if (code < 8)
                                    log("  robocopy exit code " + code + " (success) for " + target.DestPath);
                                else
                                    log("  robocopy exit code " + code + " (ERROR) for " + target.DestPath);
                            }
                        }
                        catch (Exception ex)
                        {
                            log("  robocopy failed to start: " + ex.Message);
                        }
                    }
                }
                catch (Exception ex)
                {
                    log("ERROR processing server " + server + ": " + ex.Message);
                }
                finally
                {
                    if (server.Trim().ToLower() != "local")
                    {
                        // net use \\server\C$ /delete /y
                        string deleteArgs = "\\\\" + server + "\\C$ /delete /y";
                        log("net use " + deleteArgs);
                        try
                        {
                            RunProcess("net", "use " + deleteArgs, log);
                        }
                        catch (Exception ex)
                        {
                            log("  net use /delete warning: " + ex.Message);
                        }
                    }
                }
            }
        }

        // Returns "OK", "Local", or a short error message
        public static string TestServerAccess(string server, string username, string password)
        {
            if (server.Trim().ToLower() == "local")
                return "Local";

            string share = "\\\\" + server + "\\C$";
            var psi = new ProcessStartInfo("net", "use " + share + " /user:" + username + " " + password)
            {
                UseShellExecute        = false,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
                CreateNoWindow         = true
            };
            string stdout = "";
            string stderr = "";
            int exitCode  = -1;
            using (var p = Process.Start(psi))
            {
                stdout   = p.StandardOutput.ReadToEnd();
                stderr   = p.StandardError.ReadToEnd();
                p.WaitForExit();
                exitCode = p.ExitCode;
            }

            bool ok = (exitCode == 0)
                   || stdout.ToLower().Contains("already")
                   || stderr.ToLower().Contains("already");

            if (ok)
            {
                try
                {
                    var del = new ProcessStartInfo("net", "use " + share + " /delete /y")
                    {
                        UseShellExecute        = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError  = true,
                        CreateNoWindow         = true
                    };
                    using (var dp = Process.Start(del)) dp.WaitForExit();
                }
                catch { }
                return "OK";
            }

            string msg = stderr.Trim().Length > 0 ? stderr.Trim() : stdout.Trim();
            if (msg.Length > 60) msg = msg.Substring(0, 60) + "...";
            return msg.Length > 0 ? msg : "Failed (exit " + exitCode + ")";
        }
    }

    // --------------------------------------------------------
    //  Main Form
    // --------------------------------------------------------
    public class MainForm : Form
    {
        private AppConfig _cfg = new AppConfig();

        // grpPaths controls (4 rows)
        private GroupBox _grpPaths;
        private TextBox  _txtBak, _txtUdl, _txtMimsDir, _txtLogDir;
        private Button   _btnBrowseBak, _btnBrowseUdl, _btnBrowseMimsDir, _btnBrowseLogDir;

        // grpCreds controls
        private GroupBox _grpCreds;
        private TextBox  _txtUsername, _txtPassword;

        // grpTargets controls
        private GroupBox     _grpTargets;
        private DataGridView _dgvTargets;
        private TextBox      _txtNewServer, _txtNewPath;
        private Button       _btnAddRow, _btnRemoveRow, _btnSelectAll, _btnClearAll;

        // grpOutput controls
        private GroupBox  _grpOutput;
        private RichTextBox _rtbLog;

        // Bottom panel
        private Panel       _pnlBottom;
        private Button      _btnSaveConfig, _btnRunDbOnly, _btnRunFilesOnly, _btnRunAll,
                            _btnOpenLog, _btnTestSql, _btnTestConnections;
        private ProgressBar _progBar;
        private Label       _lblStatus;

        public MainForm()
        {
            _cfg.Load();
            InitializeComponent();
            LoadUiFromConfig();
            ValidatePaths();
            this.Shown += delegate { TestAllServers(); };
        }

        // ==================================================
        //  UI Construction
        // ==================================================
        private void InitializeComponent()
        {
            this.Text          = "MIMS Update Tool  -  v2.0";
            this.Size          = new Size(870, 750);
            this.MinimumSize   = new Size(700, 580);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.Font          = new Font("Segoe UI", 9f, FontStyle.Regular);
            this.BackColor     = Color.FromArgb(40, 40, 50);
            this.ForeColor     = Color.FromArgb(220, 220, 220);

            BuildPathsGroup();
            BuildCredsGroup();
            BuildTargetsGroup();
            BuildOutputGroup();
            BuildBottomPanel();

            LayoutGroups();
            this.Resize += (s, e) => LayoutGroups();
        }

        // --------------------------------------------------
        //  Layout
        // --------------------------------------------------
        private void LayoutGroups()
        {
            int pad = 8;
            int w   = this.ClientSize.Width;
            int h   = this.ClientSize.Height;

            // Bottom panel — fixed height, docked bottom
            _pnlBottom.SetBounds(0, h - 52, w, 52);

            // grpPaths — top, fixed height 185 (4 rows)
            int pathsH = 185;
            _grpPaths.SetBounds(pad, pad, w - pad * 2, pathsH);
            LayoutPathRows();

            // grpCreds — below grpPaths, fixed height 80
            int credsTop = pad + pathsH + 6;
            int credsH   = 80;
            _grpCreds.SetBounds(pad, credsTop, w - pad * 2, credsH);
            LayoutCredsGroup();

            // grpTargets — below grpCreds, fixed height 200
            int targetsTop = credsTop + credsH + 6;
            int targetsH   = 200;
            _grpTargets.SetBounds(pad, targetsTop, w - pad * 2, targetsH);
            LayoutTargetsGroup();

            // grpOutput — fills remaining space above pnlBottom
            int outTop = targetsTop + targetsH + 6;
            int outH   = h - 52 - outTop - pad;
            if (outH < 60) outH = 60;
            _grpOutput.SetBounds(pad, outTop, w - pad * 2, outH);
            _rtbLog.SetBounds(6, 18, _grpOutput.ClientSize.Width - 12, _grpOutput.ClientSize.Height - 24);
        }

        // ---- Paths group (4 rows) ----

        private void BuildPathsGroup()
        {
            _grpPaths = new GroupBox
            {
                Text      = "File Paths",
                ForeColor = Color.FromArgb(140, 200, 255),
                BackColor = Color.FromArgb(35, 35, 45)
            };

            int lw = 115;
            int bw = 100;
            int rh = 24;
            int p  = 8;

            CreatePathRow(_grpPaths, 0, "Backup (.bak):", lw, bw, rh, p, out _txtBak,     out _btnBrowseBak);
            CreatePathRow(_grpPaths, 1, "UDL File:",      lw, bw, rh, p, out _txtUdl,     out _btnBrowseUdl);
            CreatePathRow(_grpPaths, 2, "MIMS Source:",   lw, bw, rh, p, out _txtMimsDir, out _btnBrowseMimsDir);
            CreatePathRow(_grpPaths, 3, "Log Folder:",    lw, bw, rh, p, out _txtLogDir,  out _btnBrowseLogDir);

            _btnBrowseBak.Click += delegate
            {
                using (var dlg = new OpenFileDialog())
                {
                    dlg.Title  = "Select SQL Backup File";
                    dlg.Filter = "SQL Backup|*.bak|All Files|*.*";
                    if (!string.IsNullOrEmpty(_txtBak.Text) && File.Exists(_txtBak.Text))
                    {
                        dlg.FileName         = _txtBak.Text;
                        dlg.InitialDirectory = Path.GetDirectoryName(_txtBak.Text);
                    }
                    if (dlg.ShowDialog() == DialogResult.OK)
                    {
                        _txtBak.Text = dlg.FileName;
                        ValidatePaths();
                    }
                }
            };

            _btnBrowseUdl.Click += delegate
            {
                using (var dlg = new OpenFileDialog())
                {
                    dlg.Title  = "Select UDL File";
                    dlg.Filter = "Data Link|*.udl|All Files|*.*";
                    if (!string.IsNullOrEmpty(_txtUdl.Text) && File.Exists(_txtUdl.Text))
                    {
                        dlg.FileName         = _txtUdl.Text;
                        dlg.InitialDirectory = Path.GetDirectoryName(_txtUdl.Text);
                    }
                    if (dlg.ShowDialog() == DialogResult.OK)
                    {
                        _txtUdl.Text = dlg.FileName;
                        ValidatePaths();
                    }
                }
            };

            _btnBrowseMimsDir.Click += delegate
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "Select MIMS Source Folder";
                    if (Directory.Exists(_txtMimsDir.Text))
                        dlg.SelectedPath = _txtMimsDir.Text;
                    if (dlg.ShowDialog() == DialogResult.OK)
                        _txtMimsDir.Text = dlg.SelectedPath;
                }
            };

            _btnBrowseLogDir.Click += delegate
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = "Select Log Output Folder";
                    if (Directory.Exists(_txtLogDir.Text))
                        dlg.SelectedPath = _txtLogDir.Text;
                    if (dlg.ShowDialog() == DialogResult.OK)
                        _txtLogDir.Text = dlg.SelectedPath;
                }
            };

            _txtBak.TextChanged += (s, e) => ValidatePaths();
            _txtUdl.TextChanged += (s, e) => ValidatePaths();

            this.Controls.Add(_grpPaths);
        }

        private static void CreatePathRow(GroupBox parent, int rowIndex,
            string labelText, int labelW, int btnW, int rowH, int pad,
            out TextBox txt, out Button btn)
        {
            int y = 20 + rowIndex * (rowH + 6);
            int x = pad;

            var lbl = new Label
            {
                Text      = labelText,
                Location  = new Point(x, y + 3),
                Size      = new Size(labelW, rowH),
                ForeColor = Color.FromArgb(180, 180, 190),
                BackColor = Color.Transparent
            };
            parent.Controls.Add(lbl);

            txt = new TextBox
            {
                Location    = new Point(x + labelW + 4, y),
                Size        = new Size(200, rowH),
                BackColor   = Color.FromArgb(28, 28, 38),
                ForeColor   = Color.FromArgb(220, 220, 220),
                BorderStyle = BorderStyle.FixedSingle,
                Tag         = rowIndex
            };
            parent.Controls.Add(txt);

            btn = new Button
            {
                Text      = "Browse...",
                Location  = new Point(400, y),
                Size      = new Size(btnW, rowH),
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(55, 55, 70),
                ForeColor = Color.FromArgb(210, 210, 220),
                Tag       = rowIndex
            };
            btn.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 100);
            parent.Controls.Add(btn);
        }

        private void LayoutPathRows()
        {
            int grpW = _grpPaths.ClientSize.Width;
            int lw   = 115;
            int bw   = 100;
            int pad  = 8;
            int rowH = 24;

            // 4 rows (indices 0–3)
            var txtBoxes = new TextBox[4];
            var buttons  = new Button[4];
            foreach (Control c in _grpPaths.Controls)
            {
                if (c is TextBox && c.Tag is int)
                {
                    int idx = (int)c.Tag;
                    if (idx >= 0 && idx < 4) txtBoxes[idx] = (TextBox)c;
                }
                else if (c is Button && c.Tag is int)
                {
                    int idx = (int)c.Tag;
                    if (idx >= 0 && idx < 4) buttons[idx] = (Button)c;
                }
            }

            for (int i = 0; i < 4; i++)
            {
                if (txtBoxes[i] == null || buttons[i] == null) continue;
                int txLeft  = pad + lw + 4;
                int btnLeft = grpW - bw - pad;
                int txWidth = btnLeft - txLeft - 4;
                if (txWidth < 60) txWidth = 60;
                int y = 20 + i * (rowH + 6);
                txtBoxes[i].SetBounds(txLeft, y, txWidth, rowH);
                buttons[i].SetBounds(btnLeft, y, bw, rowH);
            }
        }

        // ---- Credentials group ----

        private void BuildCredsGroup()
        {
            _grpCreds = new GroupBox
            {
                Text      = "Remote Credentials (applied to all servers)",
                ForeColor = Color.FromArgb(140, 200, 255),
                BackColor = Color.FromArgb(35, 35, 45)
            };

            int lw  = 115;
            int rh  = 24;
            int pad = 8;

            // Row 0: Username
            var lblUser = new Label
            {
                Text      = "Username:",
                Location  = new Point(pad, 20 + 3),
                Size      = new Size(lw, rh),
                ForeColor = Color.FromArgb(180, 180, 190),
                BackColor = Color.Transparent
            };
            _grpCreds.Controls.Add(lblUser);

            _txtUsername = new TextBox
            {
                Text        = @"mcconnect\gh-helpdesk",
                Location    = new Point(pad + lw + 4, 20),
                Size        = new Size(300, rh),
                BackColor   = Color.FromArgb(28, 28, 38),
                ForeColor   = Color.FromArgb(220, 220, 220),
                BorderStyle = BorderStyle.FixedSingle,
                Tag         = 0
            };
            _grpCreds.Controls.Add(_txtUsername);

            // Row 1: Password
            var lblPass = new Label
            {
                Text      = "Password:",
                Location  = new Point(pad, 20 + rh + 6 + 3),
                Size      = new Size(lw, rh),
                ForeColor = Color.FromArgb(180, 180, 190),
                BackColor = Color.Transparent
            };
            _grpCreds.Controls.Add(lblPass);

            _txtPassword = new TextBox
            {
                Text         = "",
                PasswordChar = '*',
                Location     = new Point(pad + lw + 4, 20 + rh + 6),
                Size         = new Size(300, rh),
                BackColor    = Color.FromArgb(28, 28, 38),
                ForeColor    = Color.FromArgb(220, 220, 220),
                BorderStyle  = BorderStyle.FixedSingle,
                Tag          = 1
            };
            _grpCreds.Controls.Add(_txtPassword);

            this.Controls.Add(_grpCreds);
        }

        private void LayoutCredsGroup()
        {
            int lw   = 115;
            int pad  = 8;
            int rowH = 24;
            int grpW = _grpCreds.ClientSize.Width;

            // Resize the two textboxes to fill available width
            foreach (Control c in _grpCreds.Controls)
            {
                if (c is TextBox && c.Tag is int)
                {
                    int idx    = (int)c.Tag;
                    int txLeft = pad + lw + 4;
                    int txW    = grpW - txLeft - pad;
                    if (txW < 60) txW = 60;
                    int y = 20 + idx * (rowH + 6);
                    c.SetBounds(txLeft, y, txW, rowH);
                }
            }
        }

        // ---- Targets group ----

        private void BuildTargetsGroup()
        {
            _grpTargets = new GroupBox
            {
                Text      = "Target Servers & Paths",
                ForeColor = Color.FromArgb(140, 200, 255),
                BackColor = Color.FromArgb(35, 35, 45)
            };

            // DataGridView
            _dgvTargets = new DataGridView
            {
                AllowUserToAddRows    = false,
                AllowUserToDeleteRows = false,
                MultiSelect           = false,
                SelectionMode         = DataGridViewSelectionMode.FullRowSelect,
                EditMode              = DataGridViewEditMode.EditOnEnter,
                BackgroundColor       = Color.FromArgb(28, 28, 38),
                GridColor             = Color.FromArgb(60, 60, 80),
                BorderStyle           = BorderStyle.None,
                RowHeadersVisible     = false,
                AutoSizeColumnsMode   = DataGridViewAutoSizeColumnsMode.None,
                ScrollBars            = ScrollBars.Both
            };
            _dgvTargets.DefaultCellStyle.BackColor         = Color.FromArgb(28, 28, 38);
            _dgvTargets.DefaultCellStyle.ForeColor         = Color.FromArgb(220, 220, 220);
            _dgvTargets.DefaultCellStyle.SelectionBackColor = Color.FromArgb(0, 90, 160);
            _dgvTargets.DefaultCellStyle.SelectionForeColor = Color.White;
            _dgvTargets.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(50, 50, 65);
            _dgvTargets.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(140, 200, 255);
            _dgvTargets.EnableHeadersVisualStyles = false;
            _dgvTargets.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            _dgvTargets.ColumnHeadersHeight = 24;
            _dgvTargets.RowTemplate.Height  = 22;

            var colEnabled = new DataGridViewCheckBoxColumn
            {
                Name         = "Enabled",
                HeaderText   = "",
                Width        = 28,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None
            };
            var colServer = new DataGridViewTextBoxColumn
            {
                Name       = "Server",
                HeaderText = "Server",
                FillWeight = 45
            };
            var colPath = new DataGridViewTextBoxColumn
            {
                Name       = "DestPath",
                HeaderText = "Destination Path",
                FillWeight = 55
            };
            var colStatus = new DataGridViewTextBoxColumn
            {
                Name         = "Status",
                HeaderText   = "Status",
                Width        = 90,
                ReadOnly     = true,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None
            };
            _dgvTargets.Columns.Add(colEnabled);
            _dgvTargets.Columns.Add(colServer);
            _dgvTargets.Columns.Add(colPath);
            _dgvTargets.Columns.Add(colStatus);
            _dgvTargets.Columns["Enabled"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            _dgvTargets.Columns["Enabled"].Width        = 28;
            _dgvTargets.Columns["Server"].FillWeight    = 45;
            _dgvTargets.Columns["DestPath"].FillWeight  = 55;
            _dgvTargets.Columns["Status"].AutoSizeMode  = DataGridViewAutoSizeColumnMode.None;
            _dgvTargets.Columns["Status"].Width         = 90;
            _dgvTargets.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            _dgvTargets.Columns["Enabled"].AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
            _dgvTargets.Columns["Enabled"].Width        = 28;
            _dgvTargets.Columns["Status"].AutoSizeMode  = DataGridViewAutoSizeColumnMode.None;
            _dgvTargets.Columns["Status"].Width         = 90;

            _dgvTargets.CellFormatting += delegate(object sender, DataGridViewCellFormattingEventArgs e)
            {
                if (e.ColumnIndex < 0 || _dgvTargets.Columns[e.ColumnIndex].Name != "Status") return;
                string val = e.Value != null ? e.Value.ToString() : "";
                if (val == "OK")
                {
                    e.CellStyle.BackColor = Color.FromArgb(30, 80, 30);
                    e.CellStyle.ForeColor = Color.FromArgb(80, 220, 80);
                }
                else if (val == "Local")
                {
                    e.CellStyle.BackColor = Color.FromArgb(20, 60, 90);
                    e.CellStyle.ForeColor = Color.FromArgb(80, 180, 255);
                }
                else if (val == "Checking...")
                {
                    e.CellStyle.BackColor = Color.FromArgb(50, 50, 30);
                    e.CellStyle.ForeColor = Color.FromArgb(220, 200, 60);
                }
                else if (val.Length > 0)
                {
                    e.CellStyle.BackColor = Color.FromArgb(90, 20, 20);
                    e.CellStyle.ForeColor = Color.FromArgb(255, 80, 80);
                }
            };

            _grpTargets.Controls.Add(_dgvTargets);

            // Select All / Clear All toolbar above DGV
            _btnSelectAll = MakeSmallButton("Select All", Color.FromArgb(35, 70, 35));
            _btnSelectAll.Click += delegate
            {
                foreach (DataGridViewRow r in _dgvTargets.Rows)
                    if (!r.IsNewRow) r.Cells["Enabled"].Value = true;
            };
            _grpTargets.Controls.Add(_btnSelectAll);

            _btnClearAll = MakeSmallButton("Clear All", Color.FromArgb(55, 55, 70));
            _btnClearAll.Click += delegate
            {
                foreach (DataGridViewRow r in _dgvTargets.Rows)
                    if (!r.IsNewRow) r.Cells["Enabled"].Value = false;
            };
            _grpTargets.Controls.Add(_btnClearAll);

            // Input row below DGV
            _txtNewServer = new TextBox
            {
                Text        = "",
                BackColor   = Color.FromArgb(28, 28, 38),
                ForeColor   = Color.FromArgb(220, 220, 220),
                BorderStyle = BorderStyle.FixedSingle
            };
            _grpTargets.Controls.Add(_txtNewServer);

            _txtNewPath = new TextBox
            {
                Text        = "",
                BackColor   = Color.FromArgb(28, 28, 38),
                ForeColor   = Color.FromArgb(220, 220, 220),
                BorderStyle = BorderStyle.FixedSingle
            };
            _grpTargets.Controls.Add(_txtNewPath);

            _btnAddRow = MakeSmallButton("Add Row", Color.FromArgb(55, 55, 70));
            _btnAddRow.Click += delegate { AddTargetRow(); };
            _grpTargets.Controls.Add(_btnAddRow);

            _btnRemoveRow = MakeSmallButton("Remove Row", Color.FromArgb(55, 55, 70));
            _btnRemoveRow.Click += delegate { RemoveTargetRow(); };
            _grpTargets.Controls.Add(_btnRemoveRow);

            this.Controls.Add(_grpTargets);
        }

        private void SetPlaceholder(TextBox txt, string placeholder)
        {
            txt.Tag       = placeholder;
            txt.ForeColor = Color.FromArgb(150, 150, 160);
            txt.Text      = placeholder;

            txt.GotFocus += delegate
            {
                if (txt.Text == (string)txt.Tag)
                {
                    txt.Text      = "";
                    txt.ForeColor = Color.FromArgb(220, 220, 220);
                }
            };
            txt.LostFocus += delegate
            {
                if (txt.Text.Trim().Length == 0)
                {
                    txt.Text      = (string)txt.Tag;
                    txt.ForeColor = Color.FromArgb(150, 150, 160);
                }
            };
        }

        private string GetTextBoxValue(TextBox txt)
        {
            string placeholder = txt.Tag as string;
            string val = txt.Text.Trim();
            if (placeholder != null && val == placeholder.Trim()) return "";
            return val;
        }

        private void LayoutTargetsGroup()
        {
            int pad    = 8;
            int grpW   = _grpTargets.ClientSize.Width;
            int grpH   = _grpTargets.ClientSize.Height;
            int bh     = 24;
            int rh     = 24;
            int topBar = 18;   // y below GroupBox label

            // Top toolbar: Select All / Clear All
            _btnSelectAll.SetBounds(pad,             topBar, 80, bh);
            _btnClearAll.SetBounds(pad + 80 + 4,     topBar, 72, bh);

            // Bottom row: input + buttons
            int bottomY   = grpH - bh - pad;
            int bw        = 90;
            int btn2W     = 100;
            int totalBtnW = bw + 6 + btn2W;
            int txAreaW   = grpW - pad * 2 - totalBtnW - 8;
            if (txAreaW < 100) txAreaW = 100;
            int txW1 = txAreaW / 2 - 4;
            int txW2 = txAreaW - txW1 - 4;
            if (txW1 < 40) txW1 = 40;
            if (txW2 < 40) txW2 = 40;

            _txtNewServer.SetBounds(pad, bottomY, txW1, rh);
            _txtNewPath.SetBounds(pad + txW1 + 4, bottomY, txW2, rh);
            _btnAddRow.SetBounds(pad + txAreaW + 4, bottomY, bw, bh);
            _btnRemoveRow.SetBounds(pad + txAreaW + 4 + bw + 6, bottomY, btn2W, bh);

            // DGV fills space between toolbar and bottom row
            int dgvTop = topBar + bh + 4;
            int dgvH   = bottomY - dgvTop - pad;
            if (dgvH < 40) dgvH = 40;
            _dgvTargets.SetBounds(pad, dgvTop, grpW - pad * 2, dgvH);
        }

        private void AddTargetRow()
        {
            string server = _txtNewServer.Text.Trim();
            string path   = _txtNewPath.Text.Trim();
            if (server.Length == 0 || path.Length == 0)
            {
                MessageBox.Show("Both Server and Destination Path are required.", "Validation",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _dgvTargets.Rows.Add(false, server, path, "");
            _txtNewServer.Text = "";
            _txtNewPath.Text   = "";
            TestAllServers();
        }

        private void RemoveTargetRow()
        {
            if (_dgvTargets.SelectedRows.Count > 0)
                _dgvTargets.Rows.Remove(_dgvTargets.SelectedRows[0]);
        }

        // ---- Output group ----

        private void BuildOutputGroup()
        {
            _grpOutput = new GroupBox
            {
                Text      = "Output",
                ForeColor = Color.FromArgb(140, 200, 255),
                BackColor = Color.FromArgb(35, 35, 45)
            };

            _rtbLog = new RichTextBox
            {
                ReadOnly    = true,
                BackColor   = Color.FromArgb(20, 20, 30),
                ForeColor   = Color.LightGray,
                Font        = new Font("Consolas", 9f),
                ScrollBars  = RichTextBoxScrollBars.Both,
                WordWrap    = false,
                BorderStyle = BorderStyle.None
            };
            _grpOutput.Controls.Add(_rtbLog);
            this.Controls.Add(_grpOutput);
        }

        // ---- Bottom panel ----

        private void BuildBottomPanel()
        {
            _pnlBottom = new Panel
            {
                Height    = 52,
                BackColor = Color.FromArgb(30, 30, 40),
                Dock      = DockStyle.Bottom
            };

            _btnSaveConfig      = MakeActionButton("Save Config",     Color.FromArgb(60, 60, 70));
            _btnRunDbOnly       = MakeActionButton("DB Only",         Color.FromArgb(80, 40, 120));
            _btnRunFilesOnly    = MakeActionButton("Files Only",      Color.FromArgb(0, 95, 105));
            _btnRunAll          = MakeActionButton("Update All",      Color.FromArgb(0, 112, 192));
            _btnOpenLog         = MakeActionButton("Open Log Folder", Color.FromArgb(60, 60, 70));
            _btnTestSql         = MakeActionButton("Test SQL",        Color.FromArgb(40, 130, 40));
            _btnTestConnections = MakeActionButton("Test Connections",Color.FromArgb(100, 60, 0));
            _btnTestConnections.Size = new Size(130, 32);

            _btnSaveConfig.Click   += delegate { SaveConfig(); };
            _btnRunDbOnly.Click    += delegate { RunUpdate(true,  false); };
            _btnRunFilesOnly.Click += delegate { RunUpdate(false, true);  };
            _btnRunAll.Click       += delegate { RunUpdate(true,  true);  };
            _btnOpenLog.Click    += delegate
            {
                string logDir = _txtLogDir.Text.Trim();
                if (logDir.Length == 0) logDir = _cfg.LogDir;
                if (Directory.Exists(logDir))
                    Process.Start("explorer.exe", "\"" + logDir + "\"");
                else
                    MessageBox.Show("Log folder not found:\n" + logDir, "Not Found",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
            };
            _btnTestSql.Click         += delegate { TestSqlConnection(); };
            _btnTestConnections.Click += delegate { TestAllServers(); };

            _progBar = new ProgressBar
            {
                Style   = ProgressBarStyle.Marquee,
                Visible = false,
                Height  = 12
            };

            _lblStatus = new Label
            {
                Text      = "Ready",
                ForeColor = Color.Gray,
                BackColor = Color.Transparent,
                AutoSize  = false,
                Height    = 20,
                TextAlign = ContentAlignment.MiddleLeft
            };

            _pnlBottom.Controls.Add(_btnSaveConfig);
            _pnlBottom.Controls.Add(_btnRunDbOnly);
            _pnlBottom.Controls.Add(_btnRunFilesOnly);
            _pnlBottom.Controls.Add(_btnRunAll);
            _pnlBottom.Controls.Add(_btnOpenLog);
            _pnlBottom.Controls.Add(_btnTestSql);
            _pnlBottom.Controls.Add(_btnTestConnections);
            _pnlBottom.Controls.Add(_progBar);
            _pnlBottom.Controls.Add(_lblStatus);

            this.Controls.Add(_pnlBottom);
            _pnlBottom.SizeChanged += (s, e) => LayoutBottomPanel();
            LayoutBottomPanel();
        }

        private void LayoutBottomPanel()
        {
            int pad = 8;
            int bh  = 32;
            int top = 8;
            int x   = pad;

            // widths for each button
            int wSave  = 90;
            int wDb    = 76;
            int wFiles = 82;
            int wAll   = 88;
            int wLog   = 92;
            int wSql   = 72;
            int wTc    = 128;
            int gap    = 6;

            _btnSaveConfig.SetBounds   (x, top, wSave,  bh); x += wSave  + gap;
            _btnRunDbOnly.SetBounds    (x, top, wDb,    bh); x += wDb    + gap;
            _btnRunFilesOnly.SetBounds (x, top, wFiles, bh); x += wFiles + gap;
            _btnRunAll.SetBounds       (x, top, wAll,   bh); x += wAll   + gap;
            _btnOpenLog.SetBounds      (x, top, wLog,   bh); x += wLog   + gap;
            _btnTestSql.SetBounds      (x, top, wSql,   bh); x += wSql   + gap;
            _btnTestConnections.SetBounds(x, top, wTc,  bh); x += wTc    + gap;

            int progW = _pnlBottom.Width - x - pad;
            if (progW < 60) progW = 60;
            _progBar.SetBounds(x, 14, progW, 12);
            _lblStatus.SetBounds(x, 10, _pnlBottom.Width - x - pad, bh);
        }

        // ==================================================
        //  UI Helpers
        // ==================================================
        private static Button MakeSmallButton(string text, Color bg)
        {
            var btn = new Button
            {
                Text      = text,
                FlatStyle = FlatStyle.Flat,
                BackColor = bg,
                ForeColor = Color.FromArgb(210, 210, 220),
                Font      = new Font("Segoe UI", 8.5f)
            };
            btn.FlatAppearance.BorderColor = Color.FromArgb(80, 80, 100);
            return btn;
        }

        private static Button MakeActionButton(string text, Color bg)
        {
            var btn = new Button
            {
                Text      = text,
                FlatStyle = FlatStyle.Flat,
                Size      = new Size(112, 32),
                BackColor = bg,
                ForeColor = Color.White,
                Font      = new Font("Segoe UI", 9f, FontStyle.Bold)
            };
            btn.FlatAppearance.BorderColor = Color.FromArgb(80, 100, 140);
            return btn;
        }

        // ==================================================
        //  Config load / save
        // ==================================================
        private void LoadUiFromConfig()
        {
            _txtBak.Text      = _cfg.BakFile;
            _txtUdl.Text      = _cfg.UdlFile;
            _txtMimsDir.Text  = _cfg.MimsSourceDir;
            _txtLogDir.Text   = _cfg.LogDir;
            _txtUsername.Text = _cfg.RemoteUsername;
            _txtPassword.Text = _cfg.RemotePassword;

            // Populate grid
            _dgvTargets.Rows.Clear();
            foreach (ServerTarget t in _cfg.Targets)
                _dgvTargets.Rows.Add(false, t.Server, t.DestPath, "");
        }

        private void SaveUiToConfig()
        {
            _cfg.BakFile        = _txtBak.Text.Trim();
            _cfg.UdlFile        = _txtUdl.Text.Trim();
            _cfg.MimsSourceDir  = _txtMimsDir.Text.Trim();
            _cfg.LogDir         = _txtLogDir.Text.Trim();
            _cfg.RemoteUsername = _txtUsername.Text.Trim();
            _cfg.RemotePassword = _txtPassword.Text; // preserve case/spaces

            _cfg.Targets.Clear();
            foreach (DataGridViewRow row in _dgvTargets.Rows)
            {
                if (row.IsNewRow) continue;
                string server   = row.Cells["Server"].Value  != null ? row.Cells["Server"].Value.ToString().Trim()  : "";
                string destPath = row.Cells["DestPath"].Value != null ? row.Cells["DestPath"].Value.ToString().Trim() : "";
                if (server.Length > 0 && destPath.Length > 0)
                    _cfg.Targets.Add(new ServerTarget { Server = server, DestPath = destPath });
            }
        }

        private void SaveConfig()
        {
            SaveUiToConfig();
            try
            {
                _cfg.Save();
                SetStatus("Config saved.", Color.FromArgb(80, 220, 80));
            }
            catch (Exception ex)
            {
                MessageBox.Show("Failed to save config:\n" + ex.Message, "Error",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        // ==================================================
        //  Validation
        // ==================================================
        private void ValidatePaths()
        {
            Color bad  = Color.FromArgb(255, 220, 220);
            Color good = Color.FromArgb(28, 28, 38);

            bool bakOk = File.Exists(_txtBak.Text.Trim());
            bool udlOk = File.Exists(_txtUdl.Text.Trim());

            _txtBak.BackColor = bakOk ? good : bad;
            _txtUdl.BackColor = udlOk ? good : bad;

            if (_btnRunAll != null)
            {
                _btnRunDbOnly.Enabled  = bakOk && udlOk;
                _btnRunAll.Enabled     = bakOk && udlOk;
                // Files Only doesn't need .bak or UDL — always enabled
            }

            if (!bakOk || !udlOk)
                SetStatus("Required files missing.", Color.FromArgb(255, 130, 80));
            else
                SetStatus("Ready", Color.Gray);
        }

        // ==================================================
        //  Test SQL
        // ==================================================
        private void TestSqlConnection()
        {
            string udlPath = _txtUdl.Text.Trim();
            if (!File.Exists(udlPath))
            {
                MessageBox.Show("UDL file not found:\n" + udlPath, "Error",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            try
            {
                UdlInfo udl = UdlInfo.Parse(udlPath);
                AppendLog("Testing connection to: " + udl.DataSource + " / " + udl.InitialCatalog,
                    Color.FromArgb(80, 200, 255));
                string ver = MimsOps.TestConnection(udl);
                AppendLog("Connection OK:  " + ver, Color.FromArgb(80, 220, 80));
                SetStatus("SQL connection OK.", Color.FromArgb(80, 220, 80));
            }
            catch (Exception ex)
            {
                AppendLog("Connection FAILED: " + ex.Message, Color.FromArgb(255, 80, 80));
                SetStatus("SQL connection failed.", Color.FromArgb(255, 80, 80));
            }
        }

        // ==================================================
        //  Run Update
        // ==================================================
        private List<ServerTarget> GetSelectedTargets()
        {
            var selected = new List<ServerTarget>();
            foreach (DataGridViewRow row in _dgvTargets.Rows)
            {
                if (row.IsNewRow) continue;
                object chkVal = row.Cells["Enabled"].Value;
                bool isChecked = chkVal is bool && (bool)chkVal;
                if (!isChecked) continue;
                string server   = row.Cells["Server"].Value  != null ? row.Cells["Server"].Value.ToString().Trim()  : "";
                string destPath = row.Cells["DestPath"].Value != null ? row.Cells["DestPath"].Value.ToString().Trim() : "";
                if (server.Length > 0 && destPath.Length > 0)
                    selected.Add(new ServerTarget { Server = server, DestPath = destPath });
            }
            return selected;
        }

        private void RunUpdate(bool doDb, bool doFiles)
        {
            SaveUiToConfig();

            if (doDb)
            {
                if (!File.Exists(_cfg.BakFile))
                {
                    MessageBox.Show("Backup file not found:\n" + _cfg.BakFile, "Cannot Run",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (!File.Exists(_cfg.UdlFile))
                {
                    MessageBox.Show("UDL file not found:\n" + _cfg.UdlFile, "Cannot Run",
                        MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }

            List<ServerTarget> selectedTargets = doFiles ? GetSelectedTargets() : new List<ServerTarget>();
            if (doFiles && selectedTargets.Count == 0)
            {
                MessageBox.Show(
                    "No target servers are selected.\nTick the checkbox next to the servers you want to update.",
                    "No Targets Selected", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            // Build confirm message
            var confirmLines = new System.Text.StringBuilder();
            confirmLines.AppendLine("This will:");
            int step = 1;
            if (doDb)
            {
                confirmLines.AppendLine("  " + step++ + ". Backup current DB permissions");
                confirmLines.AppendLine("  " + step++ + ". Restore MIMS database from .bak");
                confirmLines.AppendLine("  " + step++ + ". Re-apply permissions");
            }
            if (doFiles)
            {
                confirmLines.AppendLine("  " + step++ + ". Copy MIMS files to " + selectedTargets.Count + " selected server(s)");
            }
            confirmLines.AppendLine();
            confirmLines.Append("Continue?");

            var result = MessageBox.Show(confirmLines.ToString(),
                "Confirm MIMS Update", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);

            if (result != DialogResult.Yes) return;

            _rtbLog.Clear();
            SaveConfig();

            if (!Directory.Exists(_cfg.LogDir))
                Directory.CreateDirectory(_cfg.LogDir);

            string logFile = Path.Combine(_cfg.LogDir,
                "MIMS_Update_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".log");

            StreamWriter logWriter = null;
            try { logWriter = new StreamWriter(logFile, false, Encoding.UTF8) { AutoFlush = true }; }
            catch { /* best effort */ }

            Action<string> log = delegate(string msg)
            {
                AppendLog(msg, Color.FromArgb(170, 170, 180));
                if (logWriter != null)
                    logWriter.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg);
            };
            Action<string, Color> logC = delegate(string msg, Color col)
            {
                AppendLog(msg, col);
                if (logWriter != null)
                    logWriter.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + msg);
            };

            SetRunning(true);

            // Snapshot values for background thread (avoid cross-thread UI access)
            var cfg               = _cfg;
            bool capturedDoDb     = doDb;
            bool capturedDoFiles  = doFiles;
            var  capturedTargets  = selectedTargets;

            ThreadPool.QueueUserWorkItem(delegate
            {
                bool success = false;
                int  stepNum = 1;
                try
                {
                    string mode = capturedDoDb && capturedDoFiles ? "DB + Files"
                                : capturedDoDb                    ? "DB Only"
                                :                                   "Files Only";
                    logC("=== MIMS Update Started (" + mode + "): " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===",
                        Color.FromArgb(80, 200, 255));

                    if (capturedDoDb)
                    {
                        logC("--- [Step " + stepNum++ + "] Parse UDL ---", Color.FromArgb(200, 100, 255));
                        UdlInfo udl = UdlInfo.Parse(cfg.UdlFile);
                        logC("  Server:   " + udl.DataSource,     Color.FromArgb(170, 170, 180));
                        logC("  Database: " + udl.InitialCatalog, Color.FromArgb(170, 170, 180));
                        logC("  User:     " + udl.UserId,         Color.FromArgb(170, 170, 180));

                        logC("--- [Step " + stepNum++ + "] Backup Permissions ---", Color.FromArgb(200, 100, 255));
                        List<string> perms = MimsOps.BackupPermissions(udl);
                        logC("  Captured " + perms.Count + " permission statement(s).", Color.FromArgb(80, 220, 80));

                        logC("--- [Step " + stepNum++ + "] Restore Database ---", Color.FromArgb(200, 100, 255));
                        MimsOps.RestoreDatabase(udl, cfg.BakFile, log);
                        logC("  Restore completed.", Color.FromArgb(80, 220, 80));

                        logC("--- [Step " + stepNum++ + "] Re-apply Permissions ---", Color.FromArgb(200, 100, 255));
                        MimsOps.RestorePermissions(udl, perms, log);
                        logC("  Permissions applied.", Color.FromArgb(80, 220, 80));
                    }

                    if (capturedDoFiles)
                    {
                        logC("--- [Step " + stepNum++ + "] Copy MIMS Files to " + capturedTargets.Count + " server(s) ---",
                            Color.FromArgb(200, 100, 255));
                        MimsOps.CopyMimsFiles(
                            cfg.MimsSourceDir,
                            capturedTargets,
                            cfg.RemoteUsername,
                            cfg.RemotePassword,
                            log);
                        logC("  File copy complete.", Color.FromArgb(80, 220, 80));
                    }

                    logC("=== MIMS Update Completed Successfully: " +
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " ===",
                        Color.FromArgb(80, 220, 80));
                    success = true;
                }
                catch (Exception ex)
                {
                    logC("FATAL ERROR: " + ex.Message,  Color.FromArgb(255, 80, 80));
                    logC(ex.StackTrace,                  Color.FromArgb(255, 80, 80));
                }
                finally
                {
                    if (logWriter != null) { try { logWriter.Dispose(); } catch { } }
                }

                bool finalSuccess = success;
                this.BeginInvoke((MethodInvoker)delegate
                {
                    try
                    {
                        SetRunning(false);
                        if (finalSuccess)
                            SetStatus("Update completed successfully.", Color.FromArgb(80, 220, 80));
                        else
                            SetStatus("Update FAILED - see output.", Color.FromArgb(255, 80, 80));
                    }
                    catch (Exception uiEx)
                    {
                        try
                        {
                            File.WriteAllText(
                                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log"),
                                "UI completion error: " + uiEx.ToString());
                        }
                        catch { }
                    }
                });
            });
        }

        // ==================================================
        //  Connection testing
        // ==================================================
        private void TestAllServers()
        {
            var serverRows = new Dictionary<string, List<int>>();
            for (int i = 0; i < _dgvTargets.Rows.Count; i++)
            {
                string srv = (_dgvTargets.Rows[i].Cells["Server"].Value != null
                    ? _dgvTargets.Rows[i].Cells["Server"].Value.ToString()
                    : "").Trim();
                if (srv.Length == 0) continue;
                if (!serverRows.ContainsKey(srv))
                    serverRows[srv] = new List<int>();
                serverRows[srv].Add(i);
            }

            foreach (var kv in serverRows)
            {
                string server  = kv.Key;
                List<int> rows = kv.Value;

                SetRowsStatus(rows, "Checking...");

                string capturedServer = server;
                List<int> capturedRows = rows;
                string capturedUser = _txtUsername.Text.Trim();
                string capturedPass = _txtPassword.Text.Trim();

                var thread = new Thread(delegate()
                {
                    string result = "Failed";
                    try   { result = MimsOps.TestServerAccess(capturedServer, capturedUser, capturedPass); }
                    catch (Exception ex) { result = ex.Message; }
                    SetRowsStatus(capturedRows, result);
                });
                thread.IsBackground = true;
                thread.Start();
            }
        }

        private void SetRowsStatus(List<int> rowIndices, string status)
        {
            if (_dgvTargets.InvokeRequired)
            {
                _dgvTargets.BeginInvoke((MethodInvoker)delegate { SetRowsStatus(rowIndices, status); });
                return;
            }
            foreach (int idx in rowIndices)
            {
                if (idx < _dgvTargets.Rows.Count)
                    _dgvTargets.Rows[idx].Cells["Status"].Value = status;
            }
        }

        // ==================================================
        //  Thread-safe UI helpers
        // ==================================================
        private void AppendLog(string text, Color color)
        {
            if (this.InvokeRequired)
            {
                this.BeginInvoke((MethodInvoker)delegate { AppendLog(text, color); });
                return;
            }
            _rtbLog.SelectionStart  = _rtbLog.TextLength;
            _rtbLog.SelectionLength = 0;
            _rtbLog.SelectionColor  = color;
            _rtbLog.AppendText(text + "\n");
            _rtbLog.SelectionColor  = _rtbLog.ForeColor;
            _rtbLog.ScrollToCaret();
        }

        private void SetRunning(bool running)
        {
            if (this.InvokeRequired)
            {
                this.Invoke((MethodInvoker)delegate { SetRunning(running); });
                return;
            }
            _btnRunDbOnly.Enabled    = !running;
            _btnRunFilesOnly.Enabled = !running;
            _btnRunAll.Enabled       = !running;
            _btnTestSql.Enabled      = !running;
            _btnSaveConfig.Enabled   = !running;
            _progBar.Visible       = running;
            if (running)
                SetStatus("Running...", Color.FromArgb(200, 200, 80));
        }

        private void SetStatus(string text, Color color)
        {
            if (this.InvokeRequired)
            {
                this.Invoke((MethodInvoker)delegate { SetStatus(text, color); });
                return;
            }
            _lblStatus.Text      = text;
            _lblStatus.ForeColor = color;
        }
    }

    // --------------------------------------------------------
    //  Entry point
    // --------------------------------------------------------
    internal static class Program
    {
        [STAThread]
        static void Main()
        {
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

            Application.ThreadException += delegate(object sender, System.Threading.ThreadExceptionEventArgs e)
            {
                string msg = "Unhandled UI error: " + e.Exception.Message
                           + "\n\n" + e.Exception.StackTrace;
                try
                {
                    File.WriteAllText(
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\n" + msg);
                }
                catch { }
                MessageBox.Show(msg, "MIMS Update - Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
            };

            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                string msg = "Fatal: " + e.ExceptionObject.ToString();
                try
                {
                    File.WriteAllText(
                        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "crash.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "\n" + msg);
                }
                catch { }
            };

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
