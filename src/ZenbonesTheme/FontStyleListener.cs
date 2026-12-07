using System;
using System.Collections.Generic;
using System.ComponentModel.Composition;
using System.Linq;
using System.Windows.Media;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text.Classification;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Formatting;
using Microsoft.VisualStudio.Utilities;

namespace ZenbonesTheme
{
    /// <summary>
    /// Gives each editor appearance category (one format map shared by all
    /// views of that kind) a <see cref="FontStyler"/> the first time a view
    /// using it opens.
    /// </summary>
    [Export(typeof(IWpfTextViewCreationListener))]
    [ContentType("any")]
    [TextViewRole(PredefinedTextViewRoles.Document)]
    [TextViewRole(PredefinedTextViewRoles.Interactive)]
    internal sealed class FontStyleListener : IWpfTextViewCreationListener
    {
        // Keyed by category, not by the view's format map: that is a wrapper
        // made per view, so keying by it kept a styler, and its view, alive
        // for every view ever opened.
        private readonly Dictionary<string, FontStyler> _stylers =
            new Dictionary<string, FontStyler>(StringComparer.OrdinalIgnoreCase);

        [Import]
        internal IClassificationFormatMapService ClassificationFormatMapService { get; set; }

        [Import]
        internal IEditorFormatMapService EditorFormatMapService { get; set; }

        [Import]
        internal IClassificationTypeRegistryService ClassificationTypeRegistry { get; set; }

        // Replaced in tests, which don't have a VS shell.
        internal Func<Style> EnabledStyles { get; set; } = Options.EnabledStylesOnUIThread;
        internal Action<Action> Schedule { get; set; } = FontStyler.ScheduleOnUIThread;
        internal Action<Action> ScheduleLater { get; set; } = FontStyler.ScheduleOnUIThreadLater;

        public void TextViewCreated(IWpfTextView textView)
        {
            var options = textView.Options;
            EnsureStyler(options.GetOptionValue(DefaultWpfViewOptions.AppearanceCategory));
            // A view can move to another category after it opens.
            options.OptionChanged += (sender, e) =>
            {
                if (e.OptionId == DefaultWpfViewOptions.AppearanceCategory.Name)
                {
                    EnsureStyler(options.GetOptionValue(DefaultWpfViewOptions.AppearanceCategory));
                }
            };
        }

        private void EnsureStyler(string category)
        {
            if (string.IsNullOrEmpty(category) || _stylers.ContainsKey(category))
            {
                return;
            }
            var styler = new FontStyler(
                ClassificationFormatMapService.GetClassificationFormatMap(category),
                EditorFormatMapService.GetEditorFormatMap(category),
                ClassificationTypeRegistry,
                EnabledStyles,
                Schedule,
                ScheduleLater);
            _stylers.Add(category, styler);
            styler.Apply();
        }
    }

    /// <summary>
    /// Adds zenbones' bold/italic to one classification format map while a
    /// zenbones theme is active, and takes them away again when it isn't.
    /// </summary>
    internal sealed class FontStyler
    {
        private readonly IClassificationFormatMap _formatMap;
        private readonly IEditorFormatMap _editorFormatMap;
        private readonly IClassificationTypeRegistryService _registry;
        private readonly Func<Style> _enabledStyles;
        private readonly Action<Action> _schedule;
        private readonly Action<Action> _scheduleLater;

        // Styles this class added (as opposed to ones the user set themselves).
        private readonly Dictionary<IClassificationType, Style> _added =
            new Dictionary<IClassificationType, Style>();

        // Retries while another batch is open: 40 at 250 ms is about 10 s.
        // Past that the batch may never end; its end raises a change event
        // anyway if it wrote anything, and that schedules the next apply.
        internal const int MaxRetries = 40;

        private bool _applying;
        private bool _pending;
        private bool _batching;
        private int _retries;

        public FontStyler(
            IClassificationFormatMap formatMap,
            IEditorFormatMap editorFormatMap,
            IClassificationTypeRegistryService registry,
            Func<Style> enabledStyles,
            Action<Action> schedule,
            Action<Action> scheduleLater)
        {
            _formatMap = formatMap;
            _editorFormatMap = editorFormatMap;
            _registry = registry;
            _enabledStyles = enabledStyles;
            _schedule = schedule;
            _scheduleLater = scheduleLater;

            // Theme switches and Fonts and Colors edits rebuild the format map,
            // dropping the zenbones styles, so reapply whenever it changes.
            _formatMap.ClassificationFormatMappingChanged += OnChanged;
            _editorFormatMap.FormatMappingChanged += OnChanged;
            Options.Changed += OnChanged;
        }

        private void OnChanged(object sender, EventArgs e)
        {
            if (!_applying)
            {
                _retries = 0;
                // Coalesce bursts of change events (a theme switch raises many).
                ScheduleApply(_schedule);
            }
        }

        private void ScheduleApply(Action<Action> schedule)
        {
            if (_pending)
            {
                return;
            }
            _pending = true;
            schedule(() =>
            {
                _pending = false;
                Apply();
            });
        }

        /// <summary>Runs <paramref name="action"/> on the UI thread once the current work yields.</summary>
        public static void ScheduleOnUIThread(Action action)
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync(alwaysYield: true);
                action();
            }).FileAndForget("zenbones/fontstyles/apply");
        }

        /// <summary>Runs <paramref name="action"/> on the UI thread after a short wait.</summary>
        public static void ScheduleOnUIThreadLater(Action action)
        {
            ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await System.Threading.Tasks.Task.Delay(250);
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                action();
            }).FileAndForget("zenbones/fontstyles/apply");
        }

        public void Apply()
        {
            // VS or another extension is part way through a batch update of
            // this map. Ending the styler's batch would end that one too (the
            // editor format map's batch is shared), so wait until it's done.
            if (_formatMap.IsInBatchUpdate || _editorFormatMap.IsInBatchUpdate)
            {
                if (_retries++ < MaxRetries)
                {
                    ScheduleApply(_scheduleLater);
                }
                return;
            }
            _retries = 0;

            var enabled = _enabledStyles();
            var wanted = enabled == Style.None ? null : FontStyles.ForBackground(Background());

            _applying = true;
            try
            {
                foreach (var pair in _added.ToList())
                {
                    var owned = StillOwned(pair.Key, pair.Value);
                    if (owned == Style.None)
                    {
                        continue;
                    }
                    var keep = Style.None;
                    if (wanted != null && wanted.TryGetValue(pair.Key.Classification, out var style))
                    {
                        keep = style & enabled;
                    }
                    Remove(pair.Key, owned & ~keep);
                }

                if (wanted != null)
                {
                    foreach (var pair in wanted)
                    {
                        var type = _registry.GetClassificationType(pair.Key);
                        if (type != null)
                        {
                            Add(type, pair.Value & enabled);
                        }
                    }
                }
            }
            finally
            {
                if (_batching)
                {
                    _batching = false;
                    _formatMap.EndBatchUpdate();
                }
                _applying = false;
            }
        }

        /// <summary>
        /// Writes through one batch per <see cref="Apply"/>, started only once
        /// there's something to write. Ending a batch makes every view using
        /// the map re-format, so the usual no-op apply (after an unrelated
        /// change, or the styles already in place) must not open one.
        /// </summary>
        private void SetTextProperties(IClassificationType type, TextFormattingRunProperties properties)
        {
            if (!_batching)
            {
                _formatMap.BeginBatchUpdate();
                _batching = true; // set only once the batch is open
            }
            _formatMap.SetTextProperties(type, properties);
        }

        /// <summary>
        /// Narrows the styles recorded as added to <paramref name="type"/> to
        /// what its explicit properties still show. A theme switch or a Fonts
        /// and Colors edit can rebuild the map without them, and whatever is
        /// there now came from the user or VS, so it must not be removed.
        /// </summary>
        private Style StillOwned(IClassificationType type, Style recorded)
        {
            var properties = _formatMap.GetExplicitTextProperties(type);
            var present = Style.None;
            if (!properties.BoldEmpty) present |= properties.Bold ? Style.Bold : Style.NoBold;
            if (!properties.ItalicEmpty) present |= properties.Italic ? Style.Italic : Style.NoItalic;

            var owned = recorded & present;
            if (owned == Style.None)
            {
                _added.Remove(type);
            }
            else
            {
                _added[type] = owned;
            }
            return owned;
        }

        private void Add(IClassificationType type, Style style)
        {
            var current = _formatMap.GetTextProperties(type);
            var properties = _formatMap.GetExplicitTextProperties(type);
            var missing = style;
            if (current.Bold) missing &= ~Style.Bold;
            if (current.Italic) missing &= ~Style.Italic;
            // Only cancel styles that aren't set explicitly.
            if (!properties.BoldEmpty) missing &= ~Style.NoBold;
            if (!properties.ItalicEmpty) missing &= ~Style.NoItalic;
            if (missing == Style.None)
            {
                return;
            }

            if ((missing & Style.Bold) != 0) properties = properties.SetBold(true);
            if ((missing & Style.Italic) != 0) properties = properties.SetItalic(true);
            if ((missing & Style.NoBold) != 0) properties = properties.SetBold(false);
            if ((missing & Style.NoItalic) != 0) properties = properties.SetItalic(false);
            SetTextProperties(type, properties);

            _added.TryGetValue(type, out var added);
            _added[type] = added | missing;
        }

        private void Remove(IClassificationType type, Style style)
        {
            if (style == Style.None)
            {
                return;
            }

            var properties = _formatMap.GetExplicitTextProperties(type);
            if ((style & (Style.Bold | Style.NoBold)) != 0) properties = properties.ClearBold();
            if ((style & (Style.Italic | Style.NoItalic)) != 0) properties = properties.ClearItalic();
            SetTextProperties(type, properties);

            var remaining = _added[type] & ~style;
            if (remaining == Style.None)
            {
                _added.Remove(type);
            }
            else
            {
                _added[type] = remaining;
            }
        }

        private Color Background()
        {
            var properties = _editorFormatMap.GetProperties("TextView Background");
            if (properties[EditorFormatDefinition.BackgroundBrushId] is SolidColorBrush brush)
            {
                return brush.Color;
            }
            if (properties[EditorFormatDefinition.BackgroundColorId] is Color color)
            {
                return color;
            }
            return _formatMap.DefaultTextProperties.BackgroundBrush is SolidColorBrush fallback
                ? fallback.Color
                : Colors.Transparent;
        }
    }
}
