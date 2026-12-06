using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using ModernWpf;
using ModernWpf.Controls;
using Res = SimpleRollCall.Properties.Resources;

namespace SimpleRollCall
{
    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    public partial class MainWindow : Window
    {
        private const int DrawDurationMs = 3000;

        private readonly AppConfig _config;
        private readonly DispatcherTimer _timer;
        private readonly Stopwatch _stopwatch = new();
        private readonly Random _random = new();
        private readonly List<string> _names = new();
        private List<TextBlock> _slots = new();
        private string[] _finalNames = Array.Empty<string>();
        private double[] _stopTimesMs = Array.Empty<double>();
        private bool[] _stopped = Array.Empty<bool>();
        private bool[] _locked = Array.Empty<bool>(); // manual mode: slots reserved for 只抽 people
        private readonly List<string> _pinnedPool = new(); // manual mode: names the pinned slots roll over (只抽)
        private readonly List<string> _rollingPool = new(); // manual mode: names the free slots roll over (正常)
        private bool _drawing;
        private bool _pausing;
        private bool _transitioning; // true while the settings page slides in or out
        private readonly HashSet<string> _memory = new(); // Machine learning: drawn people (temporary memory list)

        /// <summary>
        /// 欠账法 (arrears) ledger: one unit for a person is one owed draw. Every round
        /// books that person's expected share of the slots, every draw of that person
        /// settles one unit - the account therefore tracks how far the realised rate
        /// drifts from the configured weights and pulls it back. Memory only: the
        /// ledger starts empty again whenever the settings are applied.
        /// </summary>
        private readonly Dictionary<string, double> _debtLedger = new();

        public MainWindow()
        {
            InitializeComponent();

            _config = AppConfig.Current;

            // Windows may switch light/dark while the app runs; the corner radii of the
            // existing elements are refreshed on that path as well (see ThemeRadiusFix)
            ThemeManager.AddActualThemeChangedHandler(this, (_, _) => ThemeRadiusFix.Apply());

            PeopleCountBox.Value = _config.DrawCount;
            // Subscribe after the initial value is restored so startup does not rewrite the config
            PeopleCountBox.ValueChanged += PeopleCountBox_ValueChanged;

            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
            _timer.Tick += Timer_Tick;

            // The title bar back button (only shown while the settings page is open)
            var backCommand = new RelayCommand(CloseSettings);
            TitleBar.SetBackButtonCommand(this, backCommand);
            InputBindings.Add(new KeyBinding(backCommand, Key.Escape, ModifierKeys.None));

            // Windows 11 rounds the corners of the window itself; ask DWM not to, so the
            // frame matches everything inside it (see WindowCorners / SquareCorners.xaml)
            SourceInitialized += (_, _) => WindowCorners.DisableRounding(this);

            ApplySettings();

            Closed += (_, _) => _timer.Stop();
        }

        // ---------- Draw ----------

        private async void PlayButton_Click(object sender, RoutedEventArgs e)
        {
            if (_drawing)
            {
                // While drawing: the play button becomes pause; pressing it enters the stop sequence
                PauseDraw();
                return;
            }

            // First launch or no names file detected: show a notice (confirm only),
            // then open the settings screen after confirmation
            if (_names.Count == 0)
            {
                await ShowNoticeAsync(Res.NoNames);
                OpenSettings();
                return;
            }

            _finalNames = PickNames(GetDrawCount());
            if (_finalNames.Length == 0)
            {
                // Every person is filtered out by the odds rules (all weights are 0)
                await ShowNoticeAsync(Res.OddsNoOne);
                return;
            }

            StartDraw();
        }

        private void ResetButton_Click(object sender, RoutedEventArgs e) => ResetToWaiting();

        private void StartDraw()
        {
            int count = _finalNames.Length;
            _stopped = new bool[count];
            _stopTimesMs = new double[count];
            _locked = new bool[count];
            _pinnedPool.Clear();
            _rollingPool.Clear();

            if (_config.AutoStop)
            {
                // Auto stop: determinate progress bar; single draw stops at exactly 3 seconds,
                // multi draw stops slots 1..N progressively between 2.1s and 3.0s
                DrawProgress.IsIndeterminate = false;
                DrawProgress.Value = 0;
                if (count == 1)
                    _stopTimesMs[0] = DrawDurationMs;
                else
                    for (int i = 0; i < count; i++)
                        _stopTimesMs[i] = 2100 + 900.0 * i / (count - 1);
            }
            else
            {
                // Manual pause: indeterminate progress bar; pausing freezes whatever is
                // on screen and those names become the result (no second draw).
                // 只抽 people keep their own slots: those slots roll only among the
                // 只抽 people, one tick never repeating a name - so at every moment
                // every 只抽 person is on screen and pausing keeps the promise. The
                // free slots roll over the normal pool (不抽 people never show up),
                // also without repeating a name within a tick.
                DrawProgress.IsIndeterminate = true;
                BuildRollingPools();
                for (int i = 0; i < count; i++)
                {
                    _stopTimesMs[i] = double.MaxValue;
                    _locked[i] = GetWeight(_finalNames[i]) >= OddsRule.OnlyWeight;
                }
            }

            if (count == 1)
            {
                SingleText.Visibility = Visibility.Visible;
                MultiPanel.Visibility = Visibility.Collapsed;
                SingleText.Text = InitialSlotText(0, new HashSet<string>());
            }
            else
            {
                SingleText.Visibility = Visibility.Collapsed;
                MultiPanel.Visibility = Visibility.Visible;
                MultiPanel.Children.Clear();
                _slots = new List<TextBlock>();
                var used = new HashSet<string>();
                for (int i = 0; i < count; i++)
                {
                    var slot = new TextBlock
                    {
                        FontSize = 48,
                        FontWeight = FontWeights.Bold,
                        Margin = new Thickness(16, 8, 16, 8),
                        Text = InitialSlotText(i, used)
                    };
                    _slots.Add(slot);
                    MultiPanel.Children.Add(slot);
                }
            }

            _drawing = true;
            _pausing = false;
            SetPlayIcon(false); // play button switches to pause
            _stopwatch.Restart();
            _timer.Start();
        }

        /// <summary>
        /// Text a slot starts a draw with: in auto stop mode any name may flash by; in
        /// manual mode a 只抽 slot rolls over the 只抽 people and a free slot over the
        /// normal pool, each tick taking a name no other slot is showing.
        /// </summary>
        private string InitialSlotText(int index, HashSet<string> used) =>
            _config.AutoStop ? _names[_random.Next(_names.Count)]
            : NextNameFrom(_locked[index] ? _pinnedPool : _rollingPool, used);

        /// <summary>
        /// The two pools the manual draw rolls over: the 只抽 people for the slots
        /// reserved for them (those slots must always be showing every one of them),
        /// and everyone with a normal weight whom machine learning allows right now
        /// for the free slots. 不抽 people never show up at all.
        /// </summary>
        private void BuildRollingPools()
        {
            foreach (var name in _finalNames)
                if (GetWeight(name) >= OddsRule.OnlyWeight)
                    _pinnedPool.Add(name);

            foreach (var (name, weight) in BuildPool(useMemory: true))
                if (weight < OddsRule.OnlyWeight)
                    _rollingPool.Add(name);

            if (_rollingPool.Count == 0)
                foreach (var (name, weight) in BuildPool(useMemory: false))
                    if (weight < OddsRule.OnlyWeight)
                        _rollingPool.Add(name);
        }

        /// <summary>
        /// The next name for a slot of a manual draw. Names already taken this tick are
        /// avoided, so the list on screen stays duplicate-free: the 只抽 slots always
        /// show every 只抽 person between them, and freezing the draw can never
        /// produce a repeated person.
        /// </summary>
        private string NextNameFrom(List<string> pool, HashSet<string> used)
        {
            if (pool.Count == 0)
                return _names[_random.Next(_names.Count)]; // unreachable in practice - stay safe

            var candidates = new List<string>(pool.Count);
            foreach (var name in pool)
                if (!used.Contains(name))
                    candidates.Add(name);

            if (candidates.Count == 0)
                candidates.AddRange(pool); // pool smaller than the slots: a repeat is unavoidable

            var pick = candidates[_random.Next(candidates.Count)];
            used.Add(pick);
            return pick;
        }

        private void PauseDraw()
        {
            if (_pausing)
                return;

            _pausing = true;
            double now = _stopwatch.Elapsed.TotalMilliseconds;

            if (_config.AutoStop)
            {
                // Auto stop mode: enter the stop sequence — slot 1 stops immediately, each
                // following slot 0.1s later; keep any earlier scheduled stop time
                for (int i = 0; i < _stopTimesMs.Length; i++)
                    _stopTimesMs[i] = Math.Min(_stopTimesMs[i], now + i * 100.0);
            }
            else
            {
                // Manual mode: pause stops all slots immediately (no delay)
                for (int i = 0; i < _stopTimesMs.Length; i++)
                    _stopTimesMs[i] = now;
            }
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            double elapsed = _stopwatch.Elapsed.TotalMilliseconds;

            if (_config.AutoStop && !_pausing)
                DrawProgress.Value = Math.Min(100, elapsed / DrawDurationMs * 100);

            bool manual = !_config.AutoStop; // pause stops the draw: what is on screen is the result
            bool isSingle = _finalNames.Length == 1;
            bool allStopped = true;
            var usedThisTick = new HashSet<string>(); // names the free slots are showing this tick
            for (int i = 0; i < _finalNames.Length; i++)
            {
                if (_stopped[i])
                    continue;

                if (manual && _locked[i])
                {
                    // 只抽 slot in manual mode: rolls only among the 只抽 people, so
                    // its text is a valid final result at every moment - stopping it
                    // is bookkeeping only, the text never changes
                    if (elapsed >= _stopTimesMs[i])
                        _stopped[i] = true;
                    else
                        allStopped = false;
                    continue;
                }

                // Keep showing random names; the slots of a manual draw roll over their
                // own pool and never show the same name in the same tick, so freezing
                // them can never produce a repeated person
                string rolling = manual
                    ? NextNameFrom(_locked[i] ? _pinnedPool : _rollingPool, usedThisTick)
                    : _names[_random.Next(_names.Count)];
                if (isSingle) SingleText.Text = rolling;
                else _slots[i].Text = rolling;

                // This slot reached its stop time; lock in the final result
                if (elapsed >= _stopTimesMs[i])
                {
                    _stopped[i] = true;
                    if (manual)
                    {
                        // The name currently on screen IS the draw - no second pick.
                        // It came from the weighted pool and it is unique this tick,
                        // so the odds and the no-repeat rule are already honoured.
                        if (isSingle) _finalNames[0] = SingleText.Text;
                        else _finalNames[i] = _slots[i].Text;
                    }
                    else if (isSingle) SingleText.Text = _finalNames[0];
                    else _slots[i].Text = _finalNames[i];
                }
                else
                {
                    allStopped = false;
                }
            }

            // Safety net: force the stop sequence at 3 seconds in auto stop mode
            if (_config.AutoStop && !_pausing && elapsed >= DrawDurationMs)
                PauseDraw();

            if (allStopped)
                FinishDraw();
        }

        private void FinishDraw()
        {
            _timer.Stop();
            _stopwatch.Stop();
            _drawing = false;
            _pausing = false;
            DrawProgress.IsIndeterminate = false;
            DrawProgress.Value = 100;
            SetPlayIcon(true);

            // Machine learning: drawn people join the memory list; once everybody who
            // can still be drawn has been drawn, the memory is cleared and everybody
            // becomes drawable again. Weight 0 people never take part and weight 100
            // people bypass the memory, so only the people in between have to be covered.
            if (_config.MachineLearning)
            {
                foreach (var name in _finalNames)
                    _memory.Add(name);

                bool pending = false;
                foreach (var name in _names)
                {
                    int weight = GetWeight(name);
                    if (weight > 0 && weight < 100 && !_memory.Contains(name))
                    {
                        pending = true;
                        break;
                    }
                }

                if (!pending)
                    _memory.Clear();
            }
        }

        private void ResetToWaiting()
        {
            _timer.Stop();
            _stopwatch.Reset();
            _drawing = false;
            _pausing = false;
            DrawProgress.IsIndeterminate = false;
            DrawProgress.Value = 0;
            SetPlayIcon(true);
            MultiPanel.Children.Clear();
            MultiPanel.Visibility = Visibility.Collapsed;
            SingleText.Visibility = Visibility.Visible;
            SingleText.Text = Res.Waiting;
        }

        private int GetDrawCount() =>
            Math.Clamp((int)Math.Round(PeopleCountBox.Value), 1, 10);

        private void PeopleCountBox_ValueChanged(object sender, ModernWpf.Controls.NumberBoxValueChangedEventArgs e)
        {
            int count = GetDrawCount();
            if (_config.DrawCount == count)
                return;

            _config.DrawCount = count;
            _config.Save();
        }

        /// <summary>The roster, used by the odds table to offer the known people.</summary>
        internal IReadOnlyList<string> Names => _names;

        /// <summary>Whether the draw books the odds with the 欠账法 (arrears) ledger.</summary>
        private bool UseDebtAlgorithm => _config.OddsAlgorithm == "debt";

        /// <summary>
        /// Effective weight of a name according to the odds rules. A rule only counts
        /// for people that are really in the roster; disabled rules and people without
        /// a rule fall back to the normal weight of 50.
        /// </summary>
        private int GetWeight(string name)
        {
            foreach (var rule in _config.OddsRules)
            {
                if (!rule.Enabled)
                    continue;
                if (!string.Equals(rule.Name.Trim(), name, StringComparison.Ordinal))
                    continue;
                return rule.Weight;
            }

            return OddsRule.NormalWeight;
        }

        /// <summary>People that may take part in the draw, paired with their weight.</summary>
        private List<(string Name, int Weight)> BuildPool(bool useMemory)
        {
            var pool = new List<(string, int)>();
            foreach (var name in _names)
            {
                int weight = GetWeight(name);
                if (weight <= 0)
                    continue; // 爆率 0: this person is never drawn
                if (useMemory && weight < 100 && _memory.Contains(name))
                    continue; // machine learning: drawn recently
                pool.Add((name, weight));
            }

            return pool;
        }

        private string[] PickNames(int count)
        {
            var pool = BuildPool(useMemory: true);

            // 不重复 is forced for every draw: when the machine learning memory has
            // left fewer candidates than slots, it has served its round - start over
            // (the same fallback as when it blocks everybody).
            if (pool.Count < count)
            {
                _memory.Clear();
                pool = BuildPool(useMemory: false);
            }

            if (pool.Count == 0)
                return Array.Empty<string>(); // every weight is 0: nobody may be drawn

            // One pass, no repeats: the multi draw list never contains the same
            // person twice. When the pool is smaller than the requested count the
            // result is simply shorter.
            var result = new List<string>(count);
            DrawCycle(pool, count, result);
            return result.ToArray();
        }

        /// <summary>
        /// Picks up to <paramref name="slots"/> people from the pool in one round:
        /// weight 100 people are placed first (they are always drawn), the remaining
        /// slots are drawn proportionally to the weights.
        /// </summary>
        private void DrawCycle(List<(string Name, int Weight)> pool, int slots, List<string> result)
        {
            var remaining = new List<(string Name, int Weight)>(pool);

            var guaranteed = new List<string>();
            foreach (var entry in remaining)
                if (entry.Weight >= 100)
                    guaranteed.Add(entry.Name);
            Shuffle(guaranteed);

            foreach (var name in guaranteed)
            {
                if (slots == 0)
                    break;
                result.Add(name);
                slots--;
                remaining.RemoveAll(entry => entry.Name == name);
            }

            // 欠账法: book the expected share of the round for everybody still running
            // and hand the full debts out first - the random picks below stay for the
            // slots that nobody is owed yet.
            if (UseDebtAlgorithm)
                slots = DrawOwed(remaining, slots, result);

            while (slots > 0 && remaining.Count > 0)
            {
                int total = 0;
                foreach (var entry in remaining)
                    total += entry.Weight;

                int roll = _random.Next(total);
                int index = 0;
                int accumulated = 0;
                for (; index < remaining.Count - 1; index++)
                {
                    accumulated += remaining[index].Weight;
                    if (roll < accumulated)
                        break;
                }

                result.Add(remaining[index].Name);
                if (UseDebtAlgorithm)
                    SettleDebt(remaining[index].Name); // a plain draw pays one unit too
                remaining.RemoveAt(index);
                slots--;
            }
        }

        /// <summary>
        /// 欠账法 (arrears): books every remaining person's expected share of this
        /// round - slots * weight / total weight, one full unit per draw slot - into
        /// the ledger, then draws the people whose account reached one unit before
        /// touching the random picks. Their draw settles exactly one unit, so an
        /// account never runs away (the booked shares add up to the number of slots).
        ///
        /// The target rates stay the same as with the random method; what changes is
        /// how tightly they are held: no long run without a hit, no double hit that
        /// the configured odds did not ask for. Returns the slots still unassigned.
        /// </summary>
        private int DrawOwed(List<(string Name, int Weight)> remaining, int slots, List<string> result)
        {
            if (slots <= 0 || remaining.Count == 0)
                return slots;

            int total = 0;
            foreach (var entry in remaining)
                total += entry.Weight;
            if (total <= 0)
                return slots;

            var owed = new List<string>();
            foreach (var entry in remaining)
            {
                double booked = Math.Min(1.0, (double)slots * entry.Weight / total);
                double debt = _debtLedger.GetValueOrDefault(entry.Name) + booked;
                _debtLedger[entry.Name] = debt;

                if (debt >= 1.0)
                    owed.Add(entry.Name);
            }

            Shuffle(owed);
            foreach (var name in owed)
            {
                if (slots == 0)
                    break; // more people are owed than there are slots: they stay owed

                result.Add(name);
                SettleDebt(name);
                remaining.RemoveAll(entry => entry.Name == name);
                slots--;
            }

            return slots;
        }

        /// <summary>One draw pays one unit of the person's debt (may go negative: a credit).</summary>
        private void SettleDebt(string name) =>
            _debtLedger[name] = _debtLedger.GetValueOrDefault(name) - 1.0;

        private void Shuffle<T>(IList<T> list)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = _random.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }

        private void SetPlayIcon(bool play)
        {
            if (PlayButton.Content is SymbolIcon icon)
                icon.Symbol = play ? Symbol.Play : Symbol.Pause;
            PlayButton.ToolTip = play ? Res.StartTooltip : Res.PauseTooltip;
        }

        // ---------- Settings page (full screen, hosted in RootFrame) ----------

        private void SettingsButton_Click(object sender, RoutedEventArgs e) => OpenSettings();

        /// <summary>
        /// Shows the settings page on top of the whole window.
        /// A plain page inside a frame replaces the old ContentDialog, so there is no
        /// ShowAsync (and therefore no waiting on an active window) that could hang.
        /// </summary>
        internal void OpenSettings()
        {
            if (_transitioning || RootFrame.Visibility == Visibility.Visible)
                return;

            var page = new SettingsPage(_config, this);
            RootFrame.Content = page;
            RootFrame.Visibility = Visibility.Visible;
            ApplyTitleBar();
            AnimatePage(page, entering: true, onCompleted: null);
        }

        /// <summary>Called by the title bar back button (or Escape) of the settings page.</summary>
        internal void CloseSettings()
        {
            if (_transitioning || RootFrame.Visibility != Visibility.Visible)
                return;

            if (RootFrame.Content is FrameworkElement page)
            {
                // Slide the page away first, then drop it (drill-out, mirror of AnimatePage)
                _transitioning = true;
                AnimatePage(page, entering: false, onCompleted: () =>
                {
                    RootFrame.Content = null;
                    RootFrame.Visibility = Visibility.Collapsed;
                    ApplyTitleBar();
                    _transitioning = false;
                });
            }
            else
            {
                RootFrame.Content = null;
                RootFrame.Visibility = Visibility.Collapsed;
                ApplyTitleBar();
            }
        }

        /// <summary>Rebuilds the visible settings page, used after the language changed.</summary>
        internal void ReloadSettings()
        {
            if (RootFrame.Visibility == Visibility.Visible)
                RootFrame.Content = new SettingsPage(_config, this);
        }

        /// <summary>
        /// UWP style enter/leave animation: the page zooms in (grows from 90% to 100%
        /// while fading in) when it opens and zooms back out when it closes.
        /// </summary>
        private static void AnimatePage(FrameworkElement page, bool entering, Action? onCompleted)
        {
            const double zoom = 0.9; // scale the page starts from (enter) / shrinks to (leave)
            const int durationMs = 220;
            var easing = new CubicEase { EasingMode = EasingMode.EaseOut };

            var scale = new ScaleTransform(entering ? zoom : 1, entering ? zoom : 1);
            page.RenderTransformOrigin = new Point(0.5, 0.5); // zoom around the page centre
            page.RenderTransform = scale;
            page.Opacity = entering ? 0 : 1;

            var fade = new DoubleAnimation
            {
                From = page.Opacity,
                To = entering ? 1 : 0,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                EasingFunction = easing
            };
            var growX = new DoubleAnimation
            {
                From = scale.ScaleX,
                To = entering ? 1 : zoom,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                EasingFunction = easing
            };
            var growY = new DoubleAnimation
            {
                From = scale.ScaleY,
                To = entering ? 1 : zoom,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                EasingFunction = easing
            };
            Storyboard.SetTarget(fade, page);
            Storyboard.SetTargetProperty(fade, new PropertyPath(FrameworkElement.OpacityProperty));
            Storyboard.SetTarget(growX, page);
            Storyboard.SetTargetProperty(growX, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleX)"));
            Storyboard.SetTarget(growY, page);
            Storyboard.SetTargetProperty(growY, new PropertyPath("(UIElement.RenderTransform).(ScaleTransform.ScaleY)"));

            var storyboard = new Storyboard();
            storyboard.Children.Add(fade);
            storyboard.Children.Add(growX);
            storyboard.Children.Add(growY);
            storyboard.Completed += (_, _) =>
            {
                page.RenderTransform = Transform.Identity;
                onCompleted?.Invoke();
            };
            storyboard.Begin();
        }

        /// <summary>
        /// Title bar state while the settings page is shown: back button at the top-left
        /// corner and the page name as the window title (colour stays theme default).
        /// </summary>
        private void ApplyTitleBar()
        {
            bool inSettings = RootFrame.Visibility == Visibility.Visible;
            TitleBar.SetIsBackButtonVisible(this, inSettings);
            Title = inSettings ? Res.Settings : Res.WindowTitle;
        }

        /// <summary>Applies the current configuration to the running application.</summary>
        internal void ApplySettings()
        {
            CultureInfo.CurrentUICulture = _config.GetCulture();
            // A settings pass may change the roster, the weights or the algorithm:
            // start the 欠账法 ledger over so it never books against stale people.
            _debtLedger.Clear();
            ApplyTheme();
            ApplyLocalization();
            LoadNames();
            if (!_drawing)
                ResetToWaiting();
        }

        private void ApplyTheme()
        {
            ThemeManager.Current.ApplicationTheme = _config.Theme switch
            {
                "light" => ApplicationTheme.Light,
                "dark" => ApplicationTheme.Dark,
                _ => null // follow the system theme
            };

            // The switch refills the corner radius resources of the elements that are
            // already on screen: square them again (see ThemeRadiusFix).
            ThemeRadiusFix.Apply();
        }

        private void LoadNames()
        {
            _names.Clear();
            _memory.Clear(); // clear the memory list when the roster changes
            if (string.IsNullOrWhiteSpace(_config.NamesFile) || !File.Exists(_config.NamesFile))
                return;

            try
            {
                var encoding = _config.EncodingName == "gb18030" ? Encoding.GetEncoding("gb18030") : Encoding.UTF8;
                foreach (var line in File.ReadAllLines(_config.NamesFile, encoding))
                    if (!string.IsNullOrWhiteSpace(line))
                        _names.Add(line.Trim());
            }
            catch
            {
                _names.Clear(); // treat read failures as an empty roster
            }
        }

        // ---------- Localization ----------

        private void ApplyLocalization()
        {
            ApplyTitleBar(); // window title: "settings" while the settings page is open

            if (!_drawing)
            {
                SingleText.Visibility = Visibility.Visible;
                MultiPanel.Visibility = Visibility.Collapsed;
                SingleText.Text = Res.Waiting;
            }

            PlayButton.ToolTip = _drawing ? Res.PauseTooltip : Res.StartTooltip;
            ResetButton.ToolTip = Res.ResetTooltip;
            PeopleButton.ToolTip = Res.MultiAccountTooltip;
            SettingsButton.ToolTip = Res.SettingsTooltip;
            PeopleCountLabel.Text = Res.PeopleCount;
            // The settings page is rebuilt from {x:Static} resources every time it opens
        }

        private async Task ShowNoticeAsync(string message)
        {
            var dialog = new ContentDialog
            {
                Owner = this,
                Title = Res.Notice,
                Content = message,
                CloseButtonText = Res.Confirm
            };
            await dialog.ShowAsync();
        }
    }
}
