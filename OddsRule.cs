using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SimpleRollCall
{
    /// <summary>
    /// One row of the odds (爆率) table: which person is drawn with which weight.
    ///
    /// The rule is read from <see cref="AppConfig.OddsRules"/> on every draw and the
    /// weight only takes three values, chosen in the drop-down (see <see cref="Mode"/>):
    ///   只抽 (100) - the person is always drawn,
    ///   不抽 (0)   - the person is never drawn,
    ///   正常 (50)  - the default, ordinary chance.
    /// Weights from older config files fold onto 正常.
    /// </summary>
    public class OddsRule : INotifyPropertyChanged
    {
        /// <summary>The weight that means "draw normally".</summary>
        public const int NormalWeight = 50;

        /// <summary>The weight that means "never drawn".</summary>
        public const int NeverWeight = 0;

        /// <summary>The weight that means "always drawn".</summary>
        public const int OnlyWeight = 100;

        private string _name = "";
        private int _weight = NormalWeight;
        private bool _enabled = true;

        public event PropertyChangedEventHandler? PropertyChanged;

        /// <summary>Person the rule applies to; unknown names are simply ignored by the draw.</summary>
        public string Name
        {
            get => _name;
            set
            {
                var name = value ?? "";
                if (_name == name)
                    return;
                _name = name;
                OnPropertyChanged();
            }
        }

        /// <summary>
        /// Weight of the rule, always one of the three supported values: 0, 50 or 100.
        /// Anything else (old config files, stray input) folds onto 正常.
        /// </summary>
        public int Weight
        {
            get => _weight;
            set
            {
                var normalized = value switch
                {
                    NeverWeight => NeverWeight,
                    OnlyWeight => OnlyWeight,
                    _ => NormalWeight
                };
                if (_weight == normalized)
                    return;
                _weight = normalized;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Mode));
            }
        }

        /// <summary>
        /// The weight as the index of the drop-down: 0 只抽 (always), 1 不抽 (never),
        /// 2 正常 (normal).
        /// </summary>
        public int Mode
        {
            get => _weight switch
            {
                OnlyWeight => 0,
                NeverWeight => 1,
                _ => 2
            };
            set => Weight = value switch
            {
                0 => OnlyWeight,
                1 => NeverWeight,
                _ => NormalWeight
            };
        }

        /// <summary>Whether the rule takes part in the draw at all.</summary>
        public bool Enabled
        {
            get => _enabled;
            set
            {
                if (_enabled == value)
                    return;
                _enabled = value;
                OnPropertyChanged();
            }
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
