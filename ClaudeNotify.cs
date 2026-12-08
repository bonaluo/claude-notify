// ClaudeNotify - Claude Code 通知工具（Windows）
// 由 Claude Code hooks 调用，按策略播放提示音 / TTS / 弹出置顶提示窗。
// 编译：build.ps1（使用系统自带 csc.exe，.NET Framework 4.8，无需安装 SDK）
using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Media;
using System.Runtime.InteropServices;
using System.Speech.Synthesis;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace ClaudeNotify
{
    internal static class Program
    {
        private static string _baseDir;
        private static string _logDir;
        private static readonly object _logLock = new object();
        private static SoundPlayer _player;
        private static SpeechSynthesizer _synth;
        private static Thread _beepThread;

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [STAThread]
        private static int Main(string[] args)
        {
            // 必须在创建任何窗口前声明 DPI 感知，否则 Windows 会把窗口位图拉伸（4K 150% 下文字模糊）
            try { SetProcessDPIAware(); } catch { }

            _baseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
            _logDir = Path.Combine(_baseDir, "logs");
            try { Directory.CreateDirectory(_logDir); } catch { }

            try
            {
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                return Run(args);
            }
            catch (Exception ex)
            {
                Log("FATAL " + ex);
                return 1;
            }
        }

        private static int Run(string[] args)
        {
            string eventName = null;
            string profileOverride = null;
            string useProfile = null;
            string simulateState = null;
            bool fromStdin = false;
            bool dryRun = false;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                switch (a)
                {
                    case "--event":
                    case "-e":
                        if (i + 1 < args.Length) eventName = args[++i];
                        break;
                    case "--profile":
                    case "-p":
                        if (i + 1 < args.Length) profileOverride = args[++i];
                        break;
                    case "--use":
                        if (i + 1 < args.Length) useProfile = args[++i];
                        break;
                    case "--simulate-state":
                        if (i + 1 < args.Length) simulateState = args[++i];
                        break;
                    case "--test":
                        if (i + 1 < args.Length) eventName = args[++i];
                        break;
                    case "--stdin":
                        fromStdin = true;
                        break;
                    case "--dry-run":
                        dryRun = true;
                        break;
                    case "--status":
                        return PrintStatus();
                    case "--list":
                        return PrintList();
                    case "--help":
                    case "-h":
                    case "/?":
                        return PrintHelp();
                }
            }

            if (!string.IsNullOrEmpty(useProfile))
                return UseProfile(useProfile);

            if (string.IsNullOrEmpty(eventName))
            {
                PrintHelp();
                return 2;
            }

            Dictionary<string, object> input = new Dictionary<string, object>();
            if (fromStdin)
            {
                try
                {
                    string text = Console.In.ReadToEnd();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        var parsed = Json.DeserializeDict(text);
                        if (parsed != null) input = parsed;
                    }
                }
                catch (Exception ex) { Log("stdin parse error: " + ex.Message); }
            }

            return Notify(eventName, profileOverride, simulateState, input, dryRun);
        }

        private static int Notify(string eventName, string profileOverride, string simulateState,
                                  Dictionary<string, object> input, bool dryRun)
        {
            string profileName = profileOverride ?? ReadCurrentProfile();
            string profilePath = Path.Combine(_baseDir, "profiles", profileName + ".json");
            Profile profile;
            if (File.Exists(profilePath)) profile = Profile.Load(profilePath);
            else { profile = Profile.BuiltInDefault(); Log("profile not found, using built-in: " + profileName); }

            EventPolicy ev;
            if (!profile.Events.TryGetValue(eventName, out ev))
            {
                Log("event not configured: " + eventName);
                return 0;
            }

            string permissionMode = Json.Str(input, "permission_mode", "");
            string toolName = Json.Str(input, "tool_name", "");
            if (eventName == "permission" && profile.SkipBypassPermission &&
                string.Equals(permissionMode, "bypassPermissions", StringComparison.OrdinalIgnoreCase))
            {
                Log("skip permission notify: mode=bypassPermissions tool=" + toolName);
                return 0;
            }

            if (profile.ThrottleMs > 0 && IsThrottled(eventName, profile.ThrottleMs))
            {
                Log("throttled: " + eventName);
                return 0;
            }

            bool muted = false;
            bool muteKnown = Audio.TryGetMute(out muted);
            int quns = -1;
            bool locked = Native.IsLocked(out quns);

            if (simulateState != null)
            {
                muted = simulateState.Contains("muted");
                locked = simulateState.Contains("locked");
                muteKnown = true;
            }

            Dictionary<string, string> vars = BuildVars(input);

            List<string> channels = new List<string>(ev.Channels);
            bool maxAlert = profile.MaxAlert != null && profile.MaxAlert.Enabled;

            if (maxAlert)
            {
                // 强制模式：会取消静音，因此静音不影响；锁屏时弹窗不可见，改用声音
                if (locked && channels.Contains("popup"))
                {
                    channels.Remove("popup");
                    if (!channels.Contains("sound") && ev.HasSound) channels.Add("sound");
                }
            }
            else if (profile.FallbackEnabled)
            {
                ApplyFallback(channels, muted && muteKnown, locked, profile, ev);
            }

            Log(string.Format(
                "event={0} profile={1} mode={2} tool={3} muted={4}(known={5}) locked={6} quns={7} max_alert={8} channels=[{9}] dry_run={10}",
                eventName, profile.Name, permissionMode, toolName, muted, muteKnown, locked, quns, maxAlert,
                string.Join(",", channels.ToArray()), dryRun));

            if (channels.Count == 0)
            {
                Log("no channels after fallback, skip");
                return 0;
            }

            bool hasSound = channels.Contains("sound");
            bool hasPopup = channels.Contains("popup");

            if (dryRun)
            {
                string title = Replace(ev.PopupTitle, vars);
                string text = Replace(ev.PopupText, vars);
                Log("dry-run decision: sound=" + hasSound + " popup=" + hasPopup +
                    " title=\"" + title + "\" text=\"" + text + "\"");
                return 0;
            }

            MaxAlertState savedState = null;
            if (maxAlert && hasSound)
            {
                savedState = Audio.ApplyMaxAlert(profile.MaxAlert);
            }

            bool asyncAudio = hasPopup; // 有弹窗时后台播放，弹窗负责保持进程存活
            if (hasSound)
            {
                bool played = false;
                if (!string.IsNullOrEmpty(ev.Wav) && File.Exists(ev.Wav))
                {
                    PlayWav(ev.Wav, asyncAudio);
                    played = true;
                }
                if (ev.Beeps != null && ev.Beeps.Count > 0)
                {
                    PlayBeeps(ev.Beeps, asyncAudio);
                    played = true;
                }
                if (ev.TtsEnabled && !string.IsNullOrEmpty(ev.TtsText))
                {
                    Speak(ev.TtsText, vars, asyncAudio);
                }
                if (!played && (ev.TtsEnabled == false || string.IsNullOrEmpty(ev.TtsText)))
                {
                    Log("sound channel requested but no wav/beeps configured");
                }
            }

            if (hasPopup)
            {
                float scale = GetDpiScale();
                Color accent = AccentColor(ev.Accent);
                using (var form = new ToastForm(Replace(ev.PopupTitle, vars), Replace(ev.PopupText, vars),
                                                Replace(ev.PopupSubtitle, vars), ev.DurationMs, accent, scale))
                {
                    Application.Run(form);
                }
            }

            if (maxAlert && savedState != null)
            {
                Audio.RestoreState(savedState, profile.MaxAlert.Restore);
            }

            Log("done: " + eventName);
            return 0;
        }

        // ---------- 渠道兜底 ----------

        private static void ApplyFallback(List<string> channels, bool muted, bool locked,
                                          Profile p, EventPolicy ev)
        {
            bool hasSound = channels.Contains("sound");
            bool hasPopup = channels.Contains("popup");

            if (muted && locked)
            {
                ApplyRule(channels, p.WhenMutedAndLocked, ev, hasSound, hasPopup);
            }
            else if (muted)
            {
                ApplyRule(channels, p.WhenMuted, ev, hasSound, hasPopup);
            }
            else if (locked)
            {
                ApplyRule(channels, p.WhenLocked, ev, hasSound, hasPopup);
            }
        }

        private static void ApplyRule(List<string> channels, string rule, EventPolicy ev,
                                      bool hasSound, bool hasPopup)
        {
            if (string.IsNullOrEmpty(rule)) return;
            if (rule == "none")
            {
                channels.Clear();
            }
            else if (rule == "popup")
            {
                channels.Clear();
                if (ev.HasPopup) channels.Add("popup");
                else if (ev.HasSound) channels.Add("sound");
            }
            else if (rule == "sound")
            {
                channels.Clear();
                if (ev.HasSound) channels.Add("sound");
                else if (ev.HasPopup) channels.Add("popup");
            }
            // rule == "keep" 时保持不变
        }

        // ---------- 播放与显示 ----------

        private static void PlayWav(string path, bool async)
        {
            try
            {
                var player = new SoundPlayer(path);
                if (async)
                {
                    _player = player;
                    player.Play();
                }
                else
                {
                    player.PlaySync();
                    player.Dispose();
                }
            }
            catch (Exception ex) { Log("wav error: " + ex.Message); }
        }

        private static void PlayBeeps(List<BeepSpec> beeps, bool async)
        {
            if (beeps == null || beeps.Count == 0) return;
            Action playAll = delegate
            {
                foreach (BeepSpec b in beeps)
                {
                    Native.BeepSafe(b.Freq, b.Duration);
                    if (b.Gap > 0) { try { Thread.Sleep(b.Gap); } catch { } }
                }
            };
            if (async)
            {
                _beepThread = new Thread(delegate() { playAll(); });
                _beepThread.IsBackground = true;
                _beepThread.Start();
            }
            else
            {
                playAll();
            }
        }

        private static void Speak(string text, Dictionary<string, string> vars, bool async)
        {
            try
            {
                var synth = new SpeechSynthesizer();
                foreach (InstalledVoice v in synth.GetInstalledVoices())
                {
                    if (v.VoiceInfo.Culture != null &&
                        v.VoiceInfo.Culture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
                    {
                        synth.SelectVoice(v.VoiceInfo.Name);
                        break;
                    }
                }
                string spoken = Replace(text, vars);
                if (async)
                {
                    _synth = synth;
                    synth.SpeakAsync(spoken);
                }
                else
                {
                    synth.Speak(spoken);
                    synth.Dispose();
                }
            }
            catch (Exception ex) { Log("tts error: " + ex.Message); }
        }

        private static Color AccentColor(string accent)
        {
            if (string.Equals(accent, "error", StringComparison.OrdinalIgnoreCase))
                return Color.FromArgb(235, 87, 87);
            if (string.Equals(accent, "warning", StringComparison.OrdinalIgnoreCase))
                return Color.FromArgb(242, 166, 48);
            if (string.Equals(accent, "success", StringComparison.OrdinalIgnoreCase))
                return Color.FromArgb(76, 186, 118);
            return Color.FromArgb(74, 158, 255);
        }

        private static float GetDpiScale()
        {
            try
            {
                using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
                    return Math.Max(1f, g.DpiX / 96f);
            }
            catch { return 1f; }
        }

        // ---------- 输入变量 ----------

        private static Dictionary<string, string> BuildVars(Dictionary<string, object> input)
        {
            var vars = new Dictionary<string, string>();
            string errorRaw = Json.Str(input, "error", "");
            vars["error"] = ChineseError(errorRaw);
            vars["error_raw"] = errorRaw;
            vars["tool"] = Json.Str(input, "tool_name", "");
            vars["message"] = Truncate(Json.Str(input, "last_assistant_message", ""), 120);
            vars["detail"] = Truncate(Json.Str(input, "error_details", ""), 200);
            vars["question"] = Truncate(ExtractQuestion(input), 100);
            vars["notification"] = Truncate(Json.Str(input, "message", ""), 100);

            string sessionId = Json.Str(input, "session_id", "");
            string cwd = Json.Str(input, "cwd", "");
            string transcriptPath = Json.Str(input, "transcript_path", "");
            SessionMeta meta = GetSessionMeta(sessionId);
            string customTitle;
            string aiTitle;
            GetTranscriptTitles(transcriptPath, out customTitle, out aiTitle);
            string sessionName = customTitle;
            if (string.IsNullOrEmpty(sessionName)) sessionName = aiTitle;
            if (string.IsNullOrEmpty(sessionName)) sessionName = meta.Name;
            if (string.IsNullOrEmpty(sessionName)) sessionName = CwdName(cwd);
            if (string.IsNullOrEmpty(sessionName))
                sessionName = sessionId.Length > 8 ? sessionId.Substring(0, 8) : sessionId;
            vars["session"] = sessionName;
            vars["source"] = SourceName(meta.Entrypoint);
            vars["cwd"] = cwd;
            vars["cwd_name"] = CwdName(cwd);
            return vars;
        }

        private sealed class SessionMeta
        {
            public string Name = "";
            public string Entrypoint = "";
        }

        /// <summary>从 ~/.claude/sessions/*.json 中按 session_id 查找会话名与入口类型。</summary>
        private static SessionMeta GetSessionMeta(string sessionId)
        {
            var meta = new SessionMeta();
            if (string.IsNullOrEmpty(sessionId)) return meta;
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".claude", "sessions");
                if (!Directory.Exists(dir)) return meta;
                long bestTs = -1;
                foreach (string file in Directory.GetFiles(dir, "*.json"))
                {
                    try
                    {
                        var d = Json.DeserializeDict(File.ReadAllText(file, Encoding.UTF8));
                        if (d == null) continue;
                        if (!string.Equals(Json.Str(d, "sessionId", ""), sessionId,
                                           StringComparison.OrdinalIgnoreCase)) continue;
                        long ts = 0;
                        object raw;
                        if (d.TryGetValue("updatedAt", out raw) && raw != null)
                        {
                            try { ts = Convert.ToInt64(raw); } catch { }
                        }
                        if (ts >= bestTs)
                        {
                            meta.Name = Json.Str(d, "name", meta.Name);
                            meta.Entrypoint = Json.Str(d, "entrypoint", meta.Entrypoint);
                            bestTs = ts;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return meta;
        }

        private static string SourceName(string entrypoint)
        {
            if (string.IsNullOrEmpty(entrypoint)) return "CLI";
            string e = entrypoint.ToLowerInvariant();
            if (e == "cli") return "CLI";
            if (e == "claude-vscode" || e == "vscode") return "VSCode";
            if (e == "claude-desktop" || e == "desktop") return "Desktop";
            if (e == "web" || e == "claude-web") return "Web";
            return entrypoint;
        }

        /// <summary>读取 transcript 中最后一条标题记录：custom-title（重命名）与 ai-title（自动标题）。</summary>
        private static void GetTranscriptTitles(string transcriptPath, out string customTitle, out string aiTitle)
        {
            customTitle = "";
            aiTitle = "";
            if (string.IsNullOrEmpty(transcriptPath) || !File.Exists(transcriptPath)) return;
            try
            {
                foreach (string line in File.ReadLines(transcriptPath, Encoding.UTF8))
                {
                    bool hasCustom = line.IndexOf("custom-title", StringComparison.Ordinal) >= 0;
                    bool hasAi = line.IndexOf("ai-title", StringComparison.Ordinal) >= 0;
                    if (!hasCustom && !hasAi) continue;
                    try
                    {
                        var d = Json.DeserializeDict(line);
                        if (d == null) continue;
                        string type = Json.Str(d, "type", "");
                        if (string.Equals(type, "custom-title", StringComparison.Ordinal))
                        {
                            string t = Json.Str(d, "customTitle", "");
                            if (!string.IsNullOrEmpty(t)) customTitle = t;
                        }
                        else if (string.Equals(type, "ai-title", StringComparison.Ordinal))
                        {
                            string t = Json.Str(d, "aiTitle", "");
                            if (!string.IsNullOrEmpty(t)) aiTitle = t;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static string CwdName(string cwd)
        {
            if (string.IsNullOrEmpty(cwd)) return "";
            try { return Path.GetFileName(cwd.TrimEnd('\\', '/')); }
            catch { return ""; }
        }

        private static string ExtractQuestion(Dictionary<string, object> input)
        {
            try
            {
                var ti = Json.Obj(input, "tool_input");
                if (ti == null) return "";
                var qs = Json.Arr(ti, "questions");
                if (qs != null && qs.Count > 0)
                {
                    var q = qs[0] as Dictionary<string, object>;
                    if (q != null) return Json.Str(q, "question", "");
                }
            }
            catch { }
            return "";
        }

        private static string ChineseError(string error)
        {
            switch (error)
            {
                case "rate_limit": return "限流";
                case "server_error": return "服务器错误";
                case "authentication_failed": return "认证失败";
                case "oauth_org_not_allowed": return "组织不允许此操作";
                case "account_on_hold": return "账户被暂停";
                case "billing_error": return "账单错误";
                case "invalid_request": return "请求无效";
                case "model_not_found": return "模型不可用";
                case "max_output_tokens": return "输出长度超限";
                case "cloud_credential_error": return "云凭证错误";
                case "unknown": return "未知错误";
                default: return string.IsNullOrEmpty(error) ? "未知错误" : error;
            }
        }

        private static string Replace(string template, Dictionary<string, string> vars)
        {
            if (string.IsNullOrEmpty(template)) return "";
            string result = template;
            foreach (var kv in vars)
                result = result.Replace("{" + kv.Key + "}", kv.Value ?? "");
            return result;
        }

        private static string Truncate(string text, int max)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string t = text.Replace("\r", " ").Replace("\n", " ").Trim();
            if (t.Length <= max) return t;
            return t.Substring(0, max) + "…";
        }

        // ---------- 节流 ----------

        private static bool IsThrottled(string eventName, int throttleMs)
        {
            string path = Path.Combine(Path.GetTempPath(), "ClaudeNotify.throttle.json");
            long now = DateTime.UtcNow.Ticks / TimeSpan.TicksPerMillisecond;
            var ticks = new Dictionary<string, object>();
            try
            {
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        var d = Json.DeserializeDict(json);
                        if (d != null) foreach (var kv in d) ticks[kv.Key] = kv.Value;
                    }
                }
            }
            catch { }

            long last = 0;
            bool throttled = false;
            if (ticks.ContainsKey(eventName))
            {
                try { last = Convert.ToInt64(ticks[eventName]); } catch { }
                if (now - last < throttleMs) throttled = true;
            }
            ticks[eventName] = now;

            try
            {
                var cleaned = new Dictionary<string, object>();
                foreach (var kv in ticks)
                {
                    long v;
                    try { v = Convert.ToInt64(kv.Value); } catch { continue; }
                    if (now - v < 60000) cleaned[kv.Key] = v;
                }
                File.WriteAllText(path, new JavaScriptSerializer().Serialize(cleaned), new UTF8Encoding(false));
            }
            catch { }
            return throttled;
        }

        // ---------- 命令 ----------

        private static string ReadCurrentProfile()
        {
            try
            {
                string path = Path.Combine(_baseDir, "config.json");
                if (File.Exists(path))
                {
                    var d = Json.DeserializeDict(File.ReadAllText(path, Encoding.UTF8));
                    string name = Json.Str(d, "profile", "");
                    if (!string.IsNullOrEmpty(name)) return name;
                }
            }
            catch { }

            // 兼容旧版 current.txt，读取后自动迁移为 config.json
            try
            {
                string legacy = Path.Combine(_baseDir, "current.txt");
                if (File.Exists(legacy))
                {
                    string name = File.ReadAllText(legacy, Encoding.UTF8).Trim();
                    if (name.Length > 0)
                    {
                        WriteConfig(name);
                        try { File.Delete(legacy); } catch { }
                        Log("migrated current.txt to config.json: " + name);
                        return name;
                    }
                }
            }
            catch { }
            return "standard";
        }

        private static void WriteConfig(string profile)
        {
            string json = "{\n  \"profile\": \"" + EscapeJson(profile) + "\"\n}\n";
            File.WriteAllText(Path.Combine(_baseDir, "config.json"), json, new UTF8Encoding(false));
        }

        private static string EscapeJson(string text)
        {
            if (text == null) return "";
            return text.Replace("\\", "\\\\").Replace("\"", "\\\"");
        }

        private static int UseProfile(string name)
        {
            string path = Path.Combine(_baseDir, "profiles", name + ".json");
            if (!File.Exists(path))
            {
                Console.WriteLine("策略不存在: " + name);
                Console.WriteLine(ProfileListText());
                return 2;
            }
            try
            {
                WriteConfig(name);
                Console.WriteLine("已切换策略: " + name);
                Log("profile switched: " + name);
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("切换失败: " + ex.Message);
                return 1;
            }
        }

        private static int PrintList()
        {
            string text = ProfileListText();
            Console.WriteLine(text);
            WriteStatusFile(text);
            return 0;
        }

        private static string ProfileListText()
        {
            var sb = new StringBuilder();
            sb.AppendLine("可用策略（目录: " + Path.Combine(_baseDir, "profiles") + "）:");
            try
            {
                string[] files = Directory.GetFiles(Path.Combine(_baseDir, "profiles"), "*.json");
                Array.Sort(files);
                foreach (string f in files)
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    string marker = name == ReadCurrentProfile() ? "  *" : "   ";
                    sb.AppendLine(marker + " " + name);
                }
            }
            catch (Exception ex) { sb.AppendLine("读取失败: " + ex.Message); }
            sb.AppendLine("当前策略: " + ReadCurrentProfile());
            return sb.ToString();
        }

        private static int PrintStatus()
        {
            var sb = new StringBuilder();
            sb.AppendLine("ClaudeNotify 状态");
            sb.AppendLine("  时间: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            bool muted; bool ok = Audio.TryGetMute(out muted);
            float vol = -1f; bool vok = Audio.TryGetVolume(out vol);
            int quns; bool locked = Native.IsLocked(out quns);
            sb.AppendLine("  静音: " + (ok ? muted.ToString() : "查询失败"));
            sb.AppendLine("  音量: " + (vok ? Math.Round(vol * 100).ToString() + "%" : "查询失败"));
            sb.AppendLine("  锁屏/不在场: " + locked + " (SHQueryUserNotificationState=" + quns + ")");
            sb.AppendLine("  当前策略: " + ReadCurrentProfile());
            sb.AppendLine();
            sb.Append(ProfileListText());
            string text = sb.ToString();
            Console.WriteLine(text);
            WriteStatusFile(text);
            return 0;
        }

        private static void WriteStatusFile(string text)
        {
            try { File.WriteAllText(Path.Combine(_logDir, "status.txt"), text, new UTF8Encoding(false)); }
            catch { }
        }

        private static int PrintHelp()
        {
            string text =
                "ClaudeNotify - Claude Code 通知工具\n" +
                "\n" +
                "用法:\n" +
                "  ClaudeNotify.exe --event <done|api_error|permission|question|idle> [--stdin] [--profile <名>]\n" +
                "  ClaudeNotify.exe --test <事件名>          模拟一次事件（用于测试）\n" +
                "  ClaudeNotify.exe --status                 查看静音/锁屏/策略状态\n" +
                "  ClaudeNotify.exe --list                   列出可用策略\n" +
                "  ClaudeNotify.exe --use <策略名>           切换当前策略\n" +
                "  ClaudeNotify.exe --dry-run --event <事件> 只输出决策，不实际提示\n" +
                "  ClaudeNotify.exe --simulate-state muted|locked|muted_locked  模拟系统状态\n" +
                "\n" +
                "策略文件: <程序目录>\\profiles\\*.json\n" +
                "当前配置: <程序目录>\\config.json（{\"profile\": \"策略名\"}）\n" +
                "日志:     <程序目录>\\logs\\notify.log\n";
            Console.WriteLine(text);
            WriteStatusFile(text);
            return 0;
        }

        // ---------- 日志 ----------

        internal static void Log(string message)
        {
            try
            {
                lock (_logLock)
                {
                    string path = Path.Combine(_logDir, "notify.log");
                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Exists && fi.Length > 1024 * 1024) fi.Delete();
                    }
                    catch { }
                    File.AppendAllText(path,
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + message + Environment.NewLine,
                        new UTF8Encoding(false));
                }
            }
            catch { }
        }
    }

    // ================= 策略 =================

    internal sealed class BeepSpec
    {
        public int Freq = 800;
        public int Duration = 150;
        public int Gap = 80;
    }

    internal sealed class MaxAlertConfig
    {
        public bool Enabled = false;
        public bool Unmute = true;
        public int Volume = 60;
        public bool Restore = true;
    }

    internal sealed class EventPolicy
    {
        public List<string> Channels = new List<string>();
        public string Wav = "";
        public List<BeepSpec> Beeps = new List<BeepSpec>();
        public bool TtsEnabled = false;
        public string TtsText = "";
        public string PopupTitle = "Claude Code";
        public string PopupText = "";
        public string PopupSubtitle = "";
        public int DurationMs = 5000;
        public string Accent = "info";

        public bool HasSound
        {
            get { return !string.IsNullOrEmpty(Wav) || (Beeps != null && Beeps.Count > 0) || TtsEnabled; }
        }
        public bool HasPopup
        {
            get { return !string.IsNullOrEmpty(PopupText) || !string.IsNullOrEmpty(PopupTitle); }
        }

        public static EventPolicy FromJson(Dictionary<string, object> d)
        {
            var e = new EventPolicy();
            var ch = Json.Arr(d, "channels");
            if (ch != null)
            {
                foreach (object c in ch) if (c is string) e.Channels.Add((string)c);
            }
            else
            {
                e.Channels.Add("sound");
                e.Channels.Add("popup");
            }

            var snd = Json.Obj(d, "sound");
            if (snd != null)
            {
                e.Wav = Json.Str(snd, "wav", "");
                var beeps = Json.Arr(snd, "beeps");
                if (beeps != null)
                {
                    foreach (object b in beeps)
                    {
                        var bd = b as Dictionary<string, object>;
                        if (bd == null) continue;
                        e.Beeps.Add(new BeepSpec
                        {
                            Freq = Json.Int(bd, "freq", 800),
                            Duration = Json.Int(bd, "duration", 150),
                            Gap = Json.Int(bd, "gap", 80)
                        });
                    }
                }
            }

            var tts = Json.Obj(d, "tts");
            if (tts != null)
            {
                e.TtsEnabled = Json.Bool(tts, "enabled", false);
                e.TtsText = Json.Str(tts, "text", "");
            }

            var pop = Json.Obj(d, "popup");
            if (pop != null)
            {
                e.PopupTitle = Json.Str(pop, "title", "Claude Code");
                e.PopupText = Json.Str(pop, "text", "");
                e.PopupSubtitle = Json.Str(pop, "subtitle", "");
                e.DurationMs = Json.Int(pop, "duration_ms", 5000);
                e.Accent = Json.Str(pop, "accent", "info");
            }
            return e;
        }
    }

    internal sealed class Profile
    {
        public string Name = "standard";
        public string Description = "";
        public bool FallbackEnabled = true;
        public string WhenMuted = "popup";
        public string WhenLocked = "sound";
        public string WhenMutedAndLocked = "none";
        public MaxAlertConfig MaxAlert = new MaxAlertConfig();
        public int ThrottleMs = 1500;
        public bool SkipBypassPermission = true;
        public Dictionary<string, EventPolicy> Events = new Dictionary<string, EventPolicy>();

        public static Profile Load(string path)
        {
            string json;
            try { json = File.ReadAllText(path, Encoding.UTF8); }
            catch (Exception ex) { Program.Log("profile read error: " + ex.Message); return BuiltInDefault(); }

            var p = new Profile();
            try
            {
                var root = Json.DeserializeDict(json);
                p.Name = Json.Str(root, "name", Path.GetFileNameWithoutExtension(path));
                p.Description = Json.Str(root, "description", "");
                var fb = Json.Obj(root, "fallback");
                if (fb != null)
                {
                    p.FallbackEnabled = Json.Bool(fb, "enabled", true);
                    p.WhenMuted = Json.Str(fb, "when_muted", p.WhenMuted);
                    p.WhenLocked = Json.Str(fb, "when_locked", p.WhenLocked);
                    p.WhenMutedAndLocked = Json.Str(fb, "when_muted_and_locked", p.WhenMutedAndLocked);
                }
                var ma = Json.Obj(root, "max_alert");
                if (ma != null)
                {
                    p.MaxAlert.Enabled = Json.Bool(ma, "enabled", false);
                    p.MaxAlert.Unmute = Json.Bool(ma, "unmute", true);
                    p.MaxAlert.Volume = Json.Int(ma, "volume", 60);
                    p.MaxAlert.Restore = Json.Bool(ma, "restore", true);
                }
                p.ThrottleMs = Json.Int(root, "throttle_ms", 1500);
                p.SkipBypassPermission = Json.Bool(root, "skip_permission_in_bypass", true);

                var events = Json.Obj(root, "events");
                if (events != null)
                {
                    foreach (var kv in events)
                    {
                        var ed = kv.Value as Dictionary<string, object>;
                        if (ed == null) continue;
                        p.Events[kv.Key] = EventPolicy.FromJson(ed);
                    }
                }
            }
            catch (Exception ex) { Program.Log("profile parse error: " + ex.Message); }

            if (p.Events.Count == 0) return BuiltInDefault();
            return p;
        }

        public static Profile BuiltInDefault()
        {
            var p = new Profile();
            p.Name = "builtin-standard";
            p.Description = "内置标准策略";

            var done = new EventPolicy();
            done.Channels = new List<string> { "sound", "popup" };
            done.Wav = @"C:\Windows\Media\Windows Notify System Generic.wav";
            done.PopupTitle = "Claude Code ({source}) · {session}";
            done.PopupText = "任务完成";
            done.PopupSubtitle = "{cwd}";
            done.DurationMs = 5000;
            done.Accent = "info";
            p.Events["done"] = done;

            var err = new EventPolicy();
            err.Channels = new List<string> { "sound", "popup" };
            err.Wav = @"C:\Windows\Media\Windows Error.wav";
            err.TtsEnabled = true;
            err.TtsText = "任务中断，{error}";
            err.PopupTitle = "Claude Code ({source}) · {session}";
            err.PopupText = "API 异常：{error}";
            err.PopupSubtitle = "{cwd}";
            err.DurationMs = 10000;
            err.Accent = "error";
            p.Events["api_error"] = err;

            var perm = new EventPolicy();
            perm.Channels = new List<string> { "sound", "popup" };
            perm.Wav = @"C:\Windows\Media\Windows Notify Messaging.wav";
            perm.PopupTitle = "Claude Code ({source}) · {session}";
            perm.PopupText = "需要你的授权：{tool}";
            perm.PopupSubtitle = "{cwd}";
            perm.DurationMs = 8000;
            perm.Accent = "warning";
            p.Events["permission"] = perm;

            var q = new EventPolicy();
            q.Channels = new List<string> { "sound", "popup" };
            q.Wav = @"C:\Windows\Media\Windows Notify Calendar.wav";
            q.PopupTitle = "Claude Code ({source}) · {session}";
            q.PopupText = "需要你回答：{question}";
            q.PopupSubtitle = "{cwd}";
            q.DurationMs = 8000;
            q.Accent = "warning";
            p.Events["question"] = q;

            var idle = new EventPolicy();
            idle.Channels = new List<string> { "popup" };
            idle.PopupTitle = "Claude Code ({source}) · {session}";
            idle.PopupText = "Claude 正在等待你";
            idle.PopupSubtitle = "{cwd}";
            idle.DurationMs = 5000;
            idle.Accent = "info";
            p.Events["idle"] = idle;
            return p;
        }
    }

    // ================= JSON 辅助 =================

    internal static class Json
    {
        private static readonly JavaScriptSerializer Ser = new JavaScriptSerializer();

        public static Dictionary<string, object> DeserializeDict(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            return Ser.Deserialize<Dictionary<string, object>>(json);
        }

        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v)) return v as Dictionary<string, object>;
            return null;
        }

        public static string Str(Dictionary<string, object> d, string key, string def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null) return Convert.ToString(v);
            return def;
        }

        public static int Int(Dictionary<string, object> d, string key, int def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt32(v); } catch { }
            }
            return def;
        }

        public static bool Bool(Dictionary<string, object> d, string key, bool def)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                if (v is bool) return (bool)v;
                try { return Convert.ToBoolean(v); } catch { }
            }
            return def;
        }

        public static List<object> Arr(Dictionary<string, object> d, string key)
        {
            object v;
            if (d == null || !d.TryGetValue(key, out v) || v == null) return null;
            var list = v as List<object>;
            if (list != null) return list;
            var arr = v as object[];
            if (arr != null) return new List<object>(arr);
            var en = v as IEnumerable;
            if (en != null && !(v is string))
            {
                var result = new List<object>();
                foreach (object item in en) result.Add(item);
                return result;
            }
            return null;
        }
    }

    // ================= Windows 原生 =================

    internal static class Native
    {
        [DllImport("shell32.dll")]
        private static extern int SHQueryUserNotificationState(out int state);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr OpenInputDesktop(int dwFlags, bool fInherit, int dwDesiredAccess);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseDesktop(IntPtr hDesktop);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool GetUserObjectInformation(IntPtr hObj, int nIndex,
            StringBuilder pvInfo, int nLength, out int lpnLengthNeeded);

        [DllImport("kernel32.dll")]
        private static extern bool Beep(int dwFreq, int dwDuration);

        public static bool IsLocked(out int quns)
        {
            quns = -1;
            try
            {
                int hr = SHQueryUserNotificationState(out quns);
                if (hr == 0) return quns == 1; // QUNS_NOT_PRESENT
            }
            catch { }

            // 退回：检查输入桌面是否为 Winlogon
            IntPtr h = IntPtr.Zero;
            try
            {
                h = OpenInputDesktop(0, false, 0x0100 /* DESKTOP_SWITCHDESKTOP */);
                if (h != IntPtr.Zero)
                {
                    var sb = new StringBuilder(256);
                    int needed;
                    if (GetUserObjectInformation(h, 2 /* UOI_NAME */, sb, sb.Capacity * 2, out needed))
                        return string.Equals(sb.ToString(), "Winlogon", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { }
            finally
            {
                if (h != IntPtr.Zero) { try { CloseDesktop(h); } catch { } }
            }
            return false;
        }

        public static void BeepSafe(int freq, int duration)
        {
            try { Beep(freq, duration); } catch { }
        }
    }

    // ================= 音频（CoreAudio） =================

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    internal class MMDeviceEnumeratorComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int stateMask, out object devices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
        int GetDevice(string id, out IMMDevice device);
        int RegisterEndpointNotificationCallback(IntPtr client);
        int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
        int OpenPropertyStore(int stgmAccess, out IntPtr properties);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        int GetState(out int state);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(IntPtr notify);
        int UnregisterControlChangeNotify(IntPtr notify);
        int GetChannelCount(out uint count);
        int SetMasterVolumeLevel(float level, ref Guid eventContext);
        int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        int GetMasterVolumeLevel(out float level);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint channel, float level, ref Guid eventContext);
        int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        int GetChannelVolumeLevel(uint channel, out float level);
        int GetChannelVolumeLevelScalar(uint channel, out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        int GetVolumeStepInfo(out uint step, out uint stepCount);
        int VolumeStepUp(ref Guid eventContext);
        int VolumeStepDown(ref Guid eventContext);
        int QueryHardwareSupport(out uint mask);
        int GetVolumeRange(out float min, out float max, out float increment);
    }

    internal sealed class MaxAlertState
    {
        public bool Muted;
        public float Volume;
        public bool Valid;
    }

    internal static class Audio
    {
        private const int E_RENDER = 0;
        private const int E_MULTIMEDIA = 1;

        private static IAudioEndpointVolume GetVolumeInterface()
        {
            var enumerator = (IMMDeviceEnumerator)(new MMDeviceEnumeratorComObject());
            IMMDevice device;
            int hr = enumerator.GetDefaultAudioEndpoint(E_RENDER, E_MULTIMEDIA, out device);
            if (hr < 0 || device == null) return null;

            Guid iid = typeof(IAudioEndpointVolume).GUID;
            object obj;
            hr = device.Activate(ref iid, 1 /* CLSCTX_INPROC_SERVER */, IntPtr.Zero, out obj);
            if (hr < 0 || obj == null) return null;
            return (IAudioEndpointVolume)obj;
        }

        public static bool TryGetMute(out bool muted)
        {
            muted = false;
            try
            {
                var vol = GetVolumeInterface();
                if (vol == null) return false;
                int hr = vol.GetMute(out muted);
                return hr >= 0;
            }
            catch { return false; }
        }

        public static bool TryGetVolume(out float volume)
        {
            volume = 0f;
            try
            {
                var vol = GetVolumeInterface();
                if (vol == null) return false;
                int hr = vol.GetMasterVolumeLevelScalar(out volume);
                return hr >= 0;
            }
            catch { return false; }
        }

        public static bool SetMute(bool mute)
        {
            try
            {
                var vol = GetVolumeInterface();
                if (vol == null) return false;
                Guid ctx = Guid.Empty;
                int hr = vol.SetMute(mute, ref ctx);
                return hr >= 0; // S_FALSE 也视为成功
            }
            catch { return false; }
        }

        public static bool SetVolume(float scalar)
        {
            try
            {
                var vol = GetVolumeInterface();
                if (vol == null) return false;
                Guid ctx = Guid.Empty;
                int hr = vol.SetMasterVolumeLevelScalar(scalar, ref ctx);
                return hr >= 0;
            }
            catch { return false; }
        }

        public static MaxAlertState ApplyMaxAlert(MaxAlertConfig cfg)
        {
            var state = new MaxAlertState();
            try
            {
                bool muted;
                float volume;
                if (TryGetMute(out muted) && TryGetVolume(out volume))
                {
                    state.Muted = muted;
                    state.Volume = volume;
                    state.Valid = true;
                }
                if (cfg.Unmute) SetMute(false);
                if (cfg.Volume > 0) SetVolume(Math.Max(0f, Math.Min(1f, cfg.Volume / 100f)));
            }
            catch (Exception ex) { Program.Log("max_alert apply error: " + ex.Message); }
            return state;
        }

        public static void RestoreState(MaxAlertState state, bool restore)
        {
            if (!restore || state == null || !state.Valid) return;
            try
            {
                SetVolume(state.Volume);
                SetMute(state.Muted);
            }
            catch (Exception ex) { Program.Log("max_alert restore error: " + ex.Message); }
        }
    }

    // ================= 置顶提示窗 =================

    internal sealed class ToastForm : Form
    {
        private readonly string _title;
        private readonly string _text;
        private readonly string _subtitle;
        private readonly Color _accent;
        private readonly float _scale;
        private readonly int _durationMs;
        private System.Windows.Forms.Timer _timer;

        public ToastForm(string title, string text, string subtitle, int durationMs, Color accent, float scale)
        {
            _title = title ?? "";
            _text = text ?? "";
            _subtitle = subtitle ?? "";
            _durationMs = durationMs;
            _accent = accent;
            _scale = scale <= 0 ? 1f : scale;

            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.Manual;
            ShowInTaskbar = false;
            TopMost = true;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            BackColor = Color.FromArgb(30, 30, 38);
            ForeColor = Color.White;

            int width = (int)(420 * _scale);
            int padX = (int)(16 * _scale);
            int padY = (int)(13 * _scale);
            int titleH = (int)(28 * _scale);
            int bodyH = (int)(26 * _scale);
            int subtitleH = string.IsNullOrEmpty(_subtitle) ? 0 : (int)(20 * _scale);
            int height = padY * 2 + titleH + bodyH + subtitleH;
            Size = new Size(width, height);

            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int margin = (int)(24 * _scale);
            Location = new Point(wa.Right - Width - margin, wa.Bottom - Height - margin);

            Click += delegate { Close(); };
            foreach (Control c in Controls) c.Click += delegate { Close(); };

            if (_durationMs > 0)
            {
                _timer = new System.Windows.Forms.Timer();
                _timer.Interval = _durationMs;
                _timer.Tick += delegate { _timer.Stop(); Close(); };
                _timer.Start();
            }
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= 0x08000000; // WS_EX_NOACTIVATE
                cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW
                return cp;
            }
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            try
            {
                int r = (int)(12 * _scale);
                using (var path = RoundRect(new Rectangle(0, 0, Width, Height), r))
                    Region = new Region(path);
            }
            catch (Exception ex) { Program.Log("toast resize error: " + ex.Message); }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            try
            {
                string regionText = "null";
                if (Region != null)
                {
                    RectangleF rf = Region.GetBounds(CreateGraphics());
                    regionText = rf.ToString();
                }
                Program.Log("toast shown bounds=" + Bounds + " region=" + regionText +
                    " visible=" + Visible + " opacity=" + Opacity);
            }
            catch (Exception ex) { Program.Log("toast shown log error: " + ex.Message); }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            int accentW = (int)(4 * _scale);
            using (var b = new SolidBrush(_accent))
                g.FillRectangle(b, 0, 0, accentW, Height);

            int left = accentW + (int)(14 * _scale);
            int top = (int)(12 * _scale);
            int width = Width - left - (int)(14 * _scale);

            // 字体用 Point 单位，DPI 感知后已按系统 DPI 渲染，不能再乘缩放系数
            using (var titleFont = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold, GraphicsUnit.Point))
            using (var bodyFont = new Font("Microsoft YaHei UI", 10f, FontStyle.Regular, GraphicsUnit.Point))
            using (var subFont = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point))
            using (var titleBrush = new SolidBrush(Color.FromArgb(242, 242, 247)))
            using (var bodyBrush = new SolidBrush(Color.FromArgb(196, 196, 208)))
            using (var subBrush = new SolidBrush(Color.FromArgb(138, 138, 152)))
            using (var sf = new StringFormat())
            {
                sf.Trimming = StringTrimming.EllipsisCharacter;
                sf.FormatFlags = StringFormatFlags.NoWrap;

                g.DrawString(_title, titleFont, titleBrush,
                    new RectangleF(left, top, width, (int)(26 * _scale)), sf);
                g.DrawString(_text, bodyFont, bodyBrush,
                    new RectangleF(left, top + (int)(28 * _scale), width, (int)(24 * _scale)), sf);
                if (!string.IsNullOrEmpty(_subtitle))
                {
                    g.DrawString(_subtitle, subFont, subBrush,
                        new RectangleF(left, top + (int)(52 * _scale), width, (int)(18 * _scale)), sf);
                }
            }
        }

        private static GraphicsPath RoundRect(Rectangle rect, int radius)
        {
            var path = new GraphicsPath();
            if (radius <= 0)
            {
                path.AddRectangle(rect);
                return path;
            }
            int d = radius * 2;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
