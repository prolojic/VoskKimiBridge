// VoskKimiBridge — фоновый голосовой ввод для Kimi Work (C#, без окна).
//
//   Insert (с любыми модификаторами) — включить/выключить микрофон
//   Win+Insert или Win+F12           — выход
//
// (F12 не используется: на этом ПК она уже занята другой программой.)
//
// Распознанный текст копируется в буфер обмена (вставка — Ctrl+V).
// Статус пишется в лог: %USERPROFILE%\vosk-kimi\bridge.log
// Работает полностью офлайн.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NAudio.Wave;
using Vosk;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace VoskKimiBridge
{
    internal static class Program
    {
        // Пути к моделям: сначала как на основном ПК, иначе — в
        // %USERPROFILE%\vosk-kimi\models, иначе — в папке models рядом с exe.
        // Так проект работает на любом компьютере без правки кода.
        private static string ResolveModelPath(string preferred, string fileName)
        {
            if (File.Exists(preferred) || Directory.Exists(preferred)) return preferred;
            var userPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "vosk-kimi", "models", fileName);
            if (File.Exists(userPath) || Directory.Exists(userPath)) return userPath;
            var localPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", fileName);
            if (File.Exists(localPath) || Directory.Exists(localPath)) return localPath;
            return preferred; // пусть упадёт с понятным исключением о пути
        }

        // Whisper: предпочитаем полную large-v3 (максимальное качество,
        // на картах от ~6 ГБ VRAM по скорости через Vulkan ≈ turbo).
        // Компактная large-v3-turbo (1,6 ГБ) — запасной вариант для
        // видеокарт с малой памятью (например 4 ГБ): грузится и работает,
        // где полная модель падает по нехватке памяти.
        private static string ResolveWhisperModelPath()
        {
            foreach (var name in new[] { "ggml-large-v3.bin", "ggml-large-v3-turbo.bin" })
            {
                var candidates = new[]
                {
                    @"C:\Users\vm1\vosk-kimi\models\" + name,
                    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                                 "vosk-kimi", "models", name),
                    Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "models", name),
                };
                foreach (var c in candidates)
                    if (File.Exists(c)) return c;
            }
            return @"C:\Users\vm1\vosk-kimi\models\ggml-large-v3.bin";
        }

        internal static readonly string ModelPath =
            ResolveModelPath(@"C:\Users\vm1\vosk-kimi\models\vosk-model-ru-0.42", "vosk-model-ru-0.42");
        internal static readonly string WhisperModelPath = ResolveWhisperModelPath();
        private static readonly string LogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "vosk-kimi", "bridge.log");

        [STAThread]
        private static void Main()
        {
            // Логируем необработанные исключения (управляемые; нативный
            // краш libvosk они не спасут, но диагностику дают).
            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
                Log($"НЕОБРАБОТАННОЕ ИСКЛЮЧЕНИЕ: {args.ExceptionObject}");
            Application.ThreadException += (_, args) =>
                Log($"Исключение UI-потока: {args.Exception}");

            // Защита от двойного запуска.
            using var mutex = new Mutex(true, @"Global\VoskKimiBridgeCSharpMutex", out bool createdNew);
            if (!createdNew)
                return;

            Log("=== Старт моста ===");
            Vosk.Vosk.SetLogLevel(-1);

            // Модель Vosk грузится В ФОНЕ внутри формы — мост поднимается
            // за секунды и готов к диктовке почти сразу (Whisper ~5 с).
            ApplicationConfiguration.Initialize();
            Application.Run(new BridgeForm());
        }

        internal static void Log(string message)
        {
            var line = $"{DateTime.Now:HH:mm:ss} {message}";
            try { File.AppendAllText(LogPath, line + Environment.NewLine); } catch { }
        }
    }

    // Скрытая форма: глобальный low-level хук клавиатуры (WH_KEYBOARD_LL).
    // Надёжнее RegisterHotKey: регистрации не «отмирают» и не отбираются
    // другими программами, а саму клавишу можно поглощать.
    internal class BridgeForm : Form
    {
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int VK_INSERT = 0x2D;
        private const int VK_LWIN = 0x5B;
        private const int VK_RWIN = 0x5C;

        private delegate IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam);
        private HookProc? _proc;
        private IntPtr _hook = IntPtr.Zero;

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        // Модель Vosk нужна только для промежуточной индикации и
        // анти-галлюцинационного фильтра; грузится в фоне. Пока не готова —
        // диктовка работает без индикации, финальный текст делает Whisper.
        private Model? _model;
        private NotifyIcon? _tray;
        private Button? _micButton;
        private WaveInEvent? _waveIn;
        private VoskRecognizer? _recognizer;
        private bool _listening;
        private readonly StringBuilder _sessionText = new();
        private readonly System.Windows.Forms.Timer _topmostTimer = new() { Interval = 1000 };
        // Блокировка доступа к распознавателю: аудио-колбэк (поток NAudio)
        // и выключение микрофона (UI-поток) не должны пересекаться —
        // иначе Dispose во время AcceptWaveform роняет libvosk.
        private readonly object _recLock = new();

        // === Whisper: основной движок финального распознавания ===
        // Vosk слушает в реальном времени и даёт промежуточный текст
        // (для индикации), но в буфер обмена попадает результат Whisper:
        // он заметно точнее (large-v3, GPU Vulkan). Инициализация ленивая —
        // в фоне после старта формы.
        private WhisperFactory? _whisperFactory;
        private readonly object _whisperLock = new();
        private MemoryStream _sessionPcm = new();
        private int _sessionId;
        private bool _whisperTranscribing;
        // Была ли в сессии речь по мнению Vosk. Whisper на чистом шуме/
        // тишине склонен к галлюцинациям («Продолжение следует…») —
        // если Vosk ничего не слышал, Whisper не вызываем вообще.
        private bool _sessionHeardSpeech;
        // Работал ли Vosk в текущей сессии (модель могла ещё грузиться).
        private bool _sessionVoskActive;

        // Константы SetWindowPos: окно всегда поверх остальных.
        private static readonly IntPtr HWND_TOPMOST = new(-1);
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_SHOWWINDOW = 0x0040;

        // Режим диктовки: Auto — язык как слышно (ru->ru, en->en);
        // RuToEn — говорим по-русски, в буфер уходит перевод на английский.
        private enum DictationMode { Auto, RuToEn }
        private DictationMode _mode = DictationMode.Auto;
        private Button? _translateButton;

        public BridgeForm()
        {
            // Плавающая мини-панель с кнопками — работает даже когда
            // клавиатурный ввод не доходит до системы (VM-режимы).
            Text = "VoskKimiBridge";
            FormBorderStyle = FormBorderStyle.FixedToolWindow;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            Size = new Size(320, 68);
            // Позиция: сохранённая пользователем (перетаскиванием), иначе
            // правый нижний угол рабочей области.
            var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
            Location = LoadButtonPosition() ?? new Point(area.Right - Width - 12, area.Bottom - Height - 12);
            _loadingPos = false;
            Move += (_, _) => { if (!_loadingPos) SaveButtonPosition(); };

            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));

            _micButton = new Button
            {
                Dock = DockStyle.Fill,
                Text = "RU/EN",
                Font = new Font("Segoe UI", 10, FontStyle.Bold)
            };
            _micButton.Click += (_, _) => ToggleMicrophone(DictationMode.Auto);

            _translateButton = new Button
            {
                Dock = DockStyle.Fill,
                Text = "RU→EN",
                Font = new Font("Segoe UI", 10, FontStyle.Bold)
            };
            _translateButton.Click += (_, _) => ToggleMicrophone(DictationMode.RuToEn);

            layout.Controls.Add(_micButton, 0, 0);
            layout.Controls.Add(_translateButton, 1, 0);
            Controls.Add(layout);

            // Обычный TopMost иногда проигрывает другим поверх-окнам.
            // Раз в секунду принудительно возвращаем кнопку на самый верх.
            _topmostTimer.Tick += (_, _) => KeepOnTop();
            _topmostTimer.Start();

            Load += (_, _) => { CreateTrayIcon(); InstallHook(); KeepOnTop(); InitWhisperInBackground(); InitVoskInBackground(); };
            FormClosed += (_, _) => Cleanup();
        }

        // Vosk грузится в фоне: окно и Whisper стартуют за секунды,
        // диктовка доступна почти сразу. До готовности Vosk промежуточная
        // индикация не работает — только финальный Whisper.
        private void InitVoskInBackground()
        {
            Task.Run(() =>
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var model = new Model(Program.ModelPath);
                    lock (_recLock) { _model = model; }
                    Program.Log($"Vosk готов за {sw.Elapsed.TotalSeconds:F0} с (фоновая загрузка)");
                }
                catch (Exception ex)
                {
                    Program.Log($"Vosk НЕ загрузился (будет только Whisper): {ex.Message}");
                }
            });
        }

        // Whisper грузится в фоне: не задерживает старт окна, а к первой
        // диктовке почти наверняка уже готова.
        private void InitWhisperInBackground()
        {
            Task.Run(() =>
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    lock (_whisperLock)
                    {
                        RuntimeOptions.RuntimeLibraryOrder = new List<RuntimeLibrary>
                        {
                            RuntimeLibrary.Vulkan,
                            RuntimeLibrary.Cuda,
                            RuntimeLibrary.Cpu
                        };
                        _whisperFactory = WhisperFactory.FromPath(Program.WhisperModelPath);
                    }
                    Program.Log($"Whisper готов за {sw.Elapsed.TotalSeconds:F0} с, рантайм: {RuntimeOptions.LoadedLibrary}, модель: {Path.GetFileName(Program.WhisperModelPath)}");
                }
                catch (Exception ex)
                {
                    Program.Log($"Whisper НЕДОСТУПЕН, остаёмся на Vosk: {ex.Message}");
                    _whisperFactory = null;
                }
            });
        }

        // === Позиция кнопки: запоминаем, куда пользователь её перетащил ===
        // Храним в %USERPROFILE%\vosk-kimi\button-pos.txt ("x;y").
        // Если сохранённая позиция вне всех экранов (смена мониторов) —
        // игнорируем, кнопка встанет в угол по умолчанию.
        private bool _loadingPos;

        private static string ButtonPosPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "vosk-kimi", "button-pos.txt");

        private Point? LoadButtonPosition()
        {
            try
            {
                var parts = File.ReadAllText(ButtonPosPath).Split(';');
                if (parts.Length == 2
                    && int.TryParse(parts[0], out int x)
                    && int.TryParse(parts[1], out int y))
                {
                    // Проверяем не только левый верхний угол, но и что всё
                    // окно влезает в экраны (окно могло стать шире, чем
                    // при сохранении позиции).
                    var vs = SystemInformation.VirtualScreen;
                    if (x >= vs.Left && y >= vs.Top
                        && x + Width <= vs.Right && y + Height <= vs.Bottom)
                    {
                        _loadingPos = true; // Move при установке Location не пишет файл
                        return new Point(x, y);
                    }
                }
            }
            catch { }
            return null;
        }

        private void SaveButtonPosition()
        {
            if (IsDisposed || Disposing || WindowState != FormWindowState.Normal) return;
            try { File.WriteAllText(ButtonPosPath, Left + ";" + Top); } catch { }
        }

        private void KeepOnTop()        {
            if (IsDisposed || Disposing) return;
            // Только поверх остальных окон. Позицию не трогаем —
            // пользователь сам перетаскивает кнопку, место запоминается.
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0,
                SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }

        private void UpdateMicButton()
        {
            UpdateModeButton(_micButton, DictationMode.Auto, "RU/EN");
            UpdateModeButton(_translateButton, DictationMode.RuToEn, "RU→EN");
        }

        private void UpdateModeButton(Button? btn, DictationMode mode, string label)
        {
            if (btn == null) return;
            bool active = _mode == mode;
            btn.Text = active ? $"{label}: {(_listening ? "ВКЛ" : "вкл.")}" : label;
            // Активный режим подсвечен: зелёный (готов) / розовый (пишет).
            // Неактивный — серый.
            btn.BackColor = !active ? Color.LightGray
                : _listening ? Color.MistyRose : Color.LightGreen;
            btn.Font = new Font(btn.Font, active ? FontStyle.Bold : FontStyle.Regular);
        }

        // Значок в трее: уведомления + переключение мышью (двойной клик),
        // на случай когда клавиатурный ввод не доходит до системы (VM и т.п.).
        private void CreateTrayIcon()
        {
            var menu = new ContextMenuStrip();
            var toggleItem = new ToolStripMenuItem("Включить микрофон");
            toggleItem.Click += (_, _) => ToggleMicrophone();
            var exitItem = new ToolStripMenuItem("Выход");
            exitItem.Click += (_, _) =>
            {
                Program.Log("Выход через меню трея.");
                Cleanup();
                Application.Exit();
            };
            menu.Items.Add(toggleItem);
            menu.Items.Add(exitItem);

            _tray = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Visible = true,
                Text = "VoskKimiBridge — микрофон выкл",
                ContextMenuStrip = menu
            };
            _tray.DoubleClick += (_, _) => ToggleMicrophone();
            UpdateTrayMenuText(toggleItem);
            _toggleMenuItem = toggleItem;
        }

        private ToolStripMenuItem? _toggleMenuItem;

        private void UpdateTrayMenuText(ToolStripMenuItem? item = null)
        {
            item ??= _toggleMenuItem;
            if (item != null)
                item.Text = _listening ? "Выключить микрофон" : "Включить микрофон";
        }

        private void Notify(string title, string text, ToolTipIcon icon = ToolTipIcon.Info, int ms = 4000)
        {
            try { _tray?.ShowBalloonTip(ms, title, text, icon); } catch { }
        }

        private void InstallHook()
        {
            _proc = HookCallback;
            _hook = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, IntPtr.Zero, 0);
            Program.Log(_hook != IntPtr.Zero
                ? "Хук клавиатуры установлен. Insert — вкл/выкл микрофона, Win+Insert — выход."
                : "ОШИБКА: не удалось установить хук клавиатуры.");
        }

        private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && wParam.ToInt32() == WM_KEYDOWN)
            {
                var kb = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if (kb.vkCode == VK_INSERT && (kb.flags & 0x4000) == 0) // без автоповтора
                {
                    bool win = (GetAsyncKeyState(VK_LWIN) & 0x8000) != 0
                            || (GetAsyncKeyState(VK_RWIN) & 0x8000) != 0;
                    if (win)
                    {
                        Program.Log("Выход по Win+Insert.");
                        BeginInvoke(() => { Cleanup(); Application.Exit(); });
                    }
                    else
                    {
                        // ВАЖНО: только через UI-поток! Прямой вызов из потока
                        // хука гонялся с аудио-колбэком и ронял libvosk
                        // (access violation, краш процесса).
                        BeginInvoke(new Action(() => ToggleMicrophone()));
                    }
                    return (IntPtr)1; // поглощаем клавишу, в приложения она не уходит
                }
            }
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        private void ToggleMicrophone(DictationMode? forceMode = null)
        {
            if (_listening)
            {
                StopMicrophone();
                Program.Log("Микрофон: ВЫКЛ");
                if (_tray != null) _tray.Text = "VoskKimiBridge — микрофон выкл";
                UpdateTrayMenuText();
                UpdateMicButton();
                BeepSignal(false);
                return;
            }

            _mode = forceMode ?? DictationMode.Auto;
            // Vosk мог ещё не догрузиться (фоновая загрузка) — тогда
            // сессия идёт без промежуточной индикации, только Whisper.
            lock (_recLock)
            {
                _recognizer = _model != null ? new VoskRecognizer(_model, 16000f) : null;
                _sessionVoskActive = _recognizer != null;
                if (_recognizer == null)
                    Program.Log("Vosk ещё грузится — индикация в этой сессии отключена.");
            }
            _waveIn = new WaveInEvent
            {
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 100
            };
            _waveIn.DataAvailable += OnAudioData;
            _waveIn.StartRecording();

            _listening = true;
            _sessionText.Clear(); // новая сессия — буфер собирается заново
            _sessionPcm = new MemoryStream(); // и сырой PCM для Whisper тоже
            _sessionHeardSpeech = false;
            _sessionId++;
            Program.Log($"Микрофон: ВКЛ — говорите (режим: {ModeName(_mode)})");
            if (_tray != null) _tray.Text = "VoskKimiBridge — микрофон ВКЛ";
            UpdateTrayMenuText();
            UpdateMicButton();
            Notify("VoskKimiBridge", "Микрофон включён — говорите", ToolTipIcon.Info, 2000);
            BeepSignal(true);
        }

        private static string ModeName(DictationMode m) =>
            m == DictationMode.RuToEn ? "RU→EN (перевод)" : "RU/EN (авто)";

        private void StopMicrophone()
        {
            _listening = false;
            if (_waveIn != null)
            {
                _waveIn.DataAvailable -= OnAudioData;
                _waveIn.StopRecording(); // ждёт завершения потока записи
                _waveIn.Dispose();
                _waveIn = null;
            }
            // Сбрасываем накопленное: если речь шла до самого выключения
            // и паузы не было — фраза иначе потерялась бы.
            // Блокировка: гарантирует, что аудио-колбэк уже не внутри
            // AcceptWaveform, когда мы освобождаем распознаватель.
            byte[] pcm;
            string? voskFinal = null;
            lock (_recLock)
            {
                if (_recognizer != null)
                {
                    try
                    {
                        voskFinal = ExtractText(_recognizer.FinalResult());
                        if (!string.IsNullOrWhiteSpace(voskFinal))
                        {
                            _sessionHeardSpeech = true;
                            Program.Log($"Финал (Vosk, индикация): {voskFinal}");
                        }
                    }
                    catch (Exception ex) { Program.Log($"ОШИБКА финализации: {ex.Message}"); }
                    try { _recognizer.Dispose(); } catch { }
                    _recognizer = null;
                }
                // Забираем сырой PCM сессии — аудио-колбэк уже остановлен
                // (DataAvailable отписан до StopRecording), гонки нет.
                pcm = _sessionPcm.ToArray();
            }
            Program.Log($"Сессия завершена, аудиобуферов: {_bufferCount}, PCM: {pcm.Length / 32000.0:F1} с");
            _bufferCount = 0;

            // Если Vosk в сессии не работал (модель догружалась) — решаем
            // по длительности: от 2 с аудио считаем, что речь была. От
            // галлюцинаций страхуют no-speech фильтр и чёрный список.
            if (!_sessionVoskActive && pcm.Length >= 32000)
                _sessionHeardSpeech = true;

            // === Финальное распознавание — Whisper (точнее Vosk) ===
            // Не вызываем Whisper, если Vosk не слышал речи (тишина/шум —
            // Whisper галлюцинирует), и если речь слишком короткая.
            // Фолбэк на Vosk — только если Whisper совсем недоступен.
            var factory = _whisperFactory;
            if (factory == null || pcm.Length < 32000 || !_sessionHeardSpeech)
            {
                if (factory != null && !_sessionHeardSpeech)
                    Program.Log("Vosk не услышал речи — Whisper пропущен (анти-галлюцинация).");
                if (factory != null && _sessionHeardSpeech && pcm.Length < 32000)
                    Program.Log("Слишком короткая речь — Whisper пропущен.");
                TranscribeFallbackVosk(voskFinal);
                return;
            }

            var sid = _sessionId;
            var mode = _mode;
            _whisperTranscribing = true;
            Notify("VoskKimiBridge", mode == DictationMode.RuToEn
                ? "Перевожу (RU→EN)…" : "Распознаю (Whisper)…", ToolTipIcon.Info, 2000);
            Task.Run(async () =>
            {
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    // PCM 16 бит signed → float [-1;1], моно 16 кГц.
                    var samples = new float[pcm.Length / 2];
                    for (int i = 0; i < samples.Length; i++)
                    {
                        short s = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8));
                        samples[i] = s / 32768f;
                    }

                    var prompt = BuildWhisperPrompt();
                    string? text = null;
                    try
                    {
                        text = await TranscribeWhisper(factory, samples, prompt, mode);
                    }
                    catch (Exception ex1)
                    {
                        // Потеря Vulkan-контекста (смена разрешения/мониторов
                        // обнуляет графический стек) ломает ВСЕ последующие
                        // вызовы со старой фабрикой. Пересоздаём и повторяем.
                        Program.Log($"ОШИБКА Whisper: {ex1.Message} — пересоздаю фабрику и пробую ещё раз.");
                        var rebuilt = RebuildWhisperFactory();
                        if (rebuilt != null)
                            text = await TranscribeWhisper(rebuilt, samples, prompt, mode);
                    }

                    if (text == null)
                    {
                        Program.Log("Whisper не справился — фолбэк на Vosk.");
                        BeginInvoke(() => TranscribeFallbackVosk(voskFinal));
                        return;
                    }

                    Program.Log($"Whisper распознал за {sw.Elapsed.TotalSeconds:F1} с: {text}");

                    if (IsWhisperHallucination(text))
                    {
                        Program.Log("Результат Whisper отброшен как типичная галлюцинация.");
                        return;
                    }

                    // Только если за это время микрофон не включили заново —
                    // иначе устаревший результат испортил бы новую сессию.
                    if (sid == _sessionId && !string.IsNullOrWhiteSpace(text))
                        BeginInvoke(() => PushToClipboard(text));
                }
                catch (Exception ex)
                {
                    Program.Log($"ОШИБКА Whisper (повтор не удался): {ex.Message}");
                    BeginInvoke(() => TranscribeFallbackVosk(voskFinal));
                }
                finally { _whisperTranscribing = false; }
            });
        }

        // Один прогон Whisper по готовым сэмплам. Бросает исключение при
        // сбое нативной части — вызывающий код решает, повторять ли.
        // Auto: язык определяем АКУСТИЧЕСКИ самим Whisper, ограничив
        // кандидатов ru/en — русская речь пишется по-русски, английская —
        // по-английски, без перевода.
        // RuToEn: говорим по-русски — Whisper переводит на английский.
        private static async Task<string> TranscribeWhisper(WhisperFactory factory, float[] samples, string? prompt, DictationMode mode)
        {
            var b = factory.CreateBuilder()
                .WithSuppressRegex(@"продолжение следует|субтитры создал|подписи создал|ставьте лайк|спасибо за просмотр");
            string? autoLang = null;
            if (mode == DictationMode.RuToEn)
            {
                b = b.WithLanguage("ru").WithTranslate()
                     .WithPrompt("Translate to English. Omit filler words: well, you know, like, basically, actually.");
                Program.Log("Режим RU→EN: принудительный русский вход + перевод на английский.");
            }
            else
            {
                using (var detector = factory.CreateBuilder().Build())
                {
                    var detection = detector.DetectLanguageWithProbability(samples, new[] { "ru", "en" });
                    autoLang = detection.language ?? "ru";
                    Program.Log($"Whisper определил язык: {autoLang} ({detection.probability:P0})");
                    b = b.WithLanguage(autoLang);
                }
            }
            // Русский промпт (термины словаря) — только для русских сессий.
            if (autoLang == "ru" && !string.IsNullOrEmpty(prompt))
                b = b.WithPrompt(prompt);
            var sb = new StringBuilder();
            using (var proc = b.Build())
            {
                await foreach (var seg in proc.ProcessAsync(samples))
                    sb.Append(seg.Text);
            }
            return sb.ToString().Trim();
        }

        // Пересоздание фабрики Whisper после потери GPU-контекста.
        // Синхронное: повторное распознавание ждёт готовой фабрики.
        private WhisperFactory? RebuildWhisperFactory()
        {
            lock (_whisperLock)
            {
                try { _whisperFactory?.Dispose(); } catch { }
                _whisperFactory = null;
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    _whisperFactory = WhisperFactory.FromPath(Program.WhisperModelPath);
                    Program.Log($"Whisper пересоздан за {sw.Elapsed.TotalSeconds:F0} с, модель: {Path.GetFileName(Program.WhisperModelPath)}");
                }
                catch (Exception ex)
                {
                    Program.Log($"Whisper НЕ пересоздался: {ex.Message}");
                }
                return _whisperFactory;
            }
        }

        // Типичные галлюцинации Whisper на тишине/музыке/шуме.
        // Сравниваем «очищенный» текст: без знаков препинания и пробелов
        // в начале/конце, регистронезависимо.
        private static readonly string[] WhisperHallucinations =
        {
            "продолжение следует",
            "продолжение следует...",
            "субтитры создавал",
            "субтитры сделал",
            "подписи создавал",
            "спасибо за просмотр",
            "ставьте лайк",
        };

        private static bool IsWhisperHallucination(string text)
        {
            var clean = text.Trim().Trim('.', '!', '?', '…', ' ').ToLowerInvariant();
            foreach (var h in WhisperHallucinations)
                if (clean == h.Trim().Trim('.', '…', ' '))
                    return true;
            return false;
        }

        // Фолбэк, если Whisper не загрузился или упал: пушим в буфер
        // финальный текст Vosk (менее точный, но лучше чем ничего).
        private void TranscribeFallbackVosk(string? voskFinal)
        {
            if (string.IsNullOrWhiteSpace(voskFinal))
            {
                Notify("VoskKimiBridge", "Текст не распознан.", ToolTipIcon.Warning, 3000);
                return;
            }
            Program.Log("Фолбэк: в буфер обмена — финал Vosk.");
            PushToClipboard(voskFinal);
        }

        // Промпт Whisper: контекст диктования + словарь терминов.
        // Помогает модели писать «Revit», «Navisworks» и т.п. английскими
        // буквами ещё до пост-обработки FixTerms.
        private static string BuildWhisperPrompt()
        {
            try
            {
                var vals = Terms
                    .Select(kv => kv.Value)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (vals.Count == 0) return "";
                // Без указания языка: фраза «на русском языке» мешала
                // автоопределению и английская речь искажалась.
                var p = "Техническая диктовка о программах, разработке и строительном ПО. Термины: "
                        + string.Join(", ", vals);
                return p.Length > 1600 ? p.Substring(0, 1600) : p;
            }
            catch { return ""; }
        }

        private int _bufferCount;

        private void OnAudioData(object? sender, WaveInEventArgs e)
        {
            lock (_recLock)
            {
                if (!_listening)
                    return;

                try
                {
                    // Сырой PCM копируем под _recLock — StopMicrophone
                    // забирает его после того же лока, гонки нет.
                    // Идёт это ВСЕГДА, даже если Vosk ещё не догрузился:
                    // Whisper получит аудио в любом случае.
                    _sessionPcm.Write(e.Buffer, 0, e.BytesRecorded);

                    _bufferCount++;
                    if (_bufferCount % 50 == 0)
                        Program.Log($"Аудио идёт: {_bufferCount} буферов"); // ~5 сек речи

                    if (_recognizer != null && _recognizer.AcceptWaveform(e.Buffer, e.BytesRecorded))
                    {
                        // Промежуточный текст Vosk — только индикация.
                        // В буфер обмена попадает финальный результат Whisper.
                        var text = ExtractText(_recognizer.Result());
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            _sessionHeardSpeech = true;
                            Program.Log($"Промежуточно (Vosk): {text}");
                            Notify("Слушаю…", text, ToolTipIcon.Info, 1500);
                        }
                    }
                }
                catch (Exception ex)
                {
                    // Управляемое исключение — логируем, процесс не роняем.
                    Program.Log($"ОШИБКА распознавания: {ex.Message}");
                }
            }
        }

        // Накапливаем текст всей сессии и кладём в буфер обмена.
        // Clipboard требует STA-потока — аудио-колбэк идёт с чужого
        // потока, поэтому вызов через BeginInvoke в UI-поток формы.
        private void PushToClipboard(string phrase)
        {
            phrase = CleanFillers(phrase);
            phrase = FixTerms(phrase);
            _sessionText.Append(phrase).Append(' ');
            var all = _sessionText.ToString();
            BeginInvoke(() =>
            {
                try { Clipboard.SetText(all); }
                catch (Exception ex) { Program.Log($"ОШИБКА буфера: {ex.Message}"); }
            });
            Notify("Распознано", phrase);
        }

        // Очистка распознанной речи от слов-паразитов. Консервативно:
        // вырезаем только явные случаи, чтобы не сломать осмысленные слова
        // («это» в «это важно» остаётся, висящее «это» перед паузой уходит).
        private static string CleanFillers(string text)
        {
            // Паразиты в начале предложения: «Ну, …», «Вот, …».
            text = Regex.Replace(text, @"(^|[.…!?]\s+)ну[,\s]+", "$1", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"(^|[.…!?]\s+)вот[,\s]+", "$1", RegexOptions.IgnoreCase);
            // Паразиты в любой позиции (сначала длинные формы!).
            string[] fillers =
            {
                "короче говоря", "как бы", "типа того",
                "собственно говоря", "вообще говоря", "на самом деле",
                "короче", "типа", "собственно", "вообще-то",
                "в общем-то", "в общем", "слушайте", "слушай",
                "you know", "basically",
            };
            foreach (var f in fillers)
                text = Regex.Replace(text, $@"(?<![\w]){Regex.Escape(f)}(?![\w])", "",
                    RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            // Одиночное «это» как пауза: стоит перед знаком препинания
            // или в конце фразы. Подряд идущие «это» тоже убираем.
            text = Regex.Replace(text, @"(?<![\w])это(?=[,.…!?)»]|$)", "", RegexOptions.IgnoreCase);
            text = Regex.Replace(text, @"(?<![\w])это\s+(?=(это[\s,.…!?]))", "", RegexOptions.IgnoreCase);
            // Хвосты после вырезания: пробелы, двойные запятые, висячие знаки.
            text = Regex.Replace(text, @"\s{2,}", " ");
            text = Regex.Replace(text, @"\s+([,.…!?])", "$1");
            text = Regex.Replace(text, @"([,;])\1+", "$1");
            text = text.Trim(' ', ',', ';', '…');
            if (text.StartsWith(", ")) text = text[2..];
            // Если фраза начиналась с паразита — поднимаем заглавную букву.
            if (text.Length > 1 && char.IsLower(text[0]) && text[0] >= 'а' && text[0] <= 'я')
                text = char.ToUpperInvariant(text[0]) + text[1..];
            return text;
        }

        // Словарь технических терминов: VosK пишет их русскими буквами
        // как слышит («гитхаб», «навис», «автокат»), а нам нужны точные
        // английские написания. Заменяем после распознавания.
        // Словарь грузится из terms.json рядом с exe. Файл можно править
        // в любой момент: бридж замечает изменение и перезагружает словарь
        // без перезапуска (проверка при каждой замене, по дате файла).
        // Ключ — как может услышать модель, значение — правильный термин.
        private static KeyValuePair<string, string>[] _terms = Array.Empty<KeyValuePair<string, string>>();
        private static DateTime _termsStamp;
        private static readonly object _termsLock = new();

        private static KeyValuePair<string, string>[] Terms
        {
            get
            {
                lock (_termsLock)
                {
                    try
                    {
                        var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "terms.json");
                        var stamp = File.Exists(path) ? File.GetLastWriteTime(path) : DateTime.MinValue;
                        if (_terms.Length == 0 || stamp != _termsStamp)
                        {
                            _terms = LoadTerms(path);
                            _termsStamp = stamp;
                            Program.Log($"Словарь терминов: {_terms.Length} форм.");
                        }
                    }
                    catch { }
                    return _terms;
                }
            }
        }

        private static KeyValuePair<string, string>[] LoadTerms(string path)
        {
            var list = new List<KeyValuePair<string, string>>();
            try
            {
                if (File.Exists(path))
                {
                    var dict = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
                    if (dict != null)
                        foreach (var kv in dict)
                            list.Add(new KeyValuePair<string, string>(kv.Key, kv.Value));
                }
            }
            catch (Exception ex) { Program.Log($"ОШИБКА загрузки terms.json: {ex.Message}"); }

            // Встроенный запасной минимум, если файла нет.
            if (list.Count == 0)
            {
                list.Add(new("гитхаб", "GitHub"));
                list.Add(new("навис", "Navisworks"));
                list.Add(new("автокад", "AutoCAD"));
                list.Add(new("ревит", "Revit"));
                list.Add(new("воск", "Vosk"));
            }

            // Сначала длинные ключи: «бим модель» должна замениться
            // раньше, чем отдельное «бим».
            list.Sort((a, b) => b.Key.Length.CompareTo(a.Key.Length));
            return list.ToArray();
        }

        private static string FixTerms(string text)
        {
            foreach (var (from, to) in Terms)
            {
                // Границы слова, чтобы «бим» не ломало «бимера» и т.п.
                text = Regex.Replace(text, $@"(?<!\w){Regex.Escape(from)}(?!\w)", to,
                    RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            }
            return text;
        }

        private void Cleanup()
        {
            _topmostTimer.Stop();
            _topmostTimer.Dispose();
            StopMicrophone();
            if (_tray != null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
            if (_hook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
            try { _model?.Dispose(); } catch { }
        }

        // Сумма уверенностей и число слов из JSON результата Vosk
        // ({"result": [{"word": "...", "conf": 0.93}, ...], "text": "..."}).
        private static string? ExtractText(string json)        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("text", out var t))
                    return t.GetString();
            }
            catch { }
            return null;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, HookProc lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll")]
        private static extern bool UnhookWindowsHookEx(IntPtr hHook);

        [DllImport("user32.dll")]
        private static extern IntPtr CallNextHookEx(IntPtr hHook, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter,
            int x, int y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        private static extern bool MessageBeep(uint type);

        private static void BeepSignal(bool on) => MessageBeep(on ? 0x30u : 0x10u);
    }

    // (Автовставка текста клавиатурными событиями больше не используется:
    //  вместо неё — копирование распознанного текста в буфер обмена.)
}
