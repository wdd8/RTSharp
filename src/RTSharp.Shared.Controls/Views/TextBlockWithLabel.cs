using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace RTSharp.Shared.Controls.Views
{
    /// <summary>
    /// A label followed by its value
    /// </summary>
    public class TextBlockWithLabel : Decorator
    {
        private readonly Run LabelRun;
        private readonly Run TextRun;

        public TextBlockWithLabel()
        {
            LabelRun = new Run(_label);
            TextRun = new Run(_text);

            // The background makes the whole line hit-testable, e.g. for a context menu
            Child = new TextBlock {
                Background = Brushes.Transparent,
                Inlines = new InlineCollection { LabelRun, new Run(" "), TextRun }
            };
        }

#region Label
        private string _label = "Label: ";

        /// <summary>
        /// Defines the <see cref="Label"/> property.
        /// </summary>
        public static readonly DirectProperty<TextBlockWithLabel, string> LabelProperty =
            AvaloniaProperty.RegisterDirect<TextBlockWithLabel, string>(
                nameof(Label),
                o => o.Label,
                (o, v) => o.Label = v);

        /// <summary>
        /// Gets or sets label text
        /// </summary>
        public string Label {
            get { return _label; }
            set {
                if (SetAndRaise(LabelProperty, ref _label, value))
                    LabelRun.Text = value;
            }
        }
#endregion Label

#region Text
        private string _text = "";

        /// <summary>
        /// Defines the <see cref="Text"/> property.
        /// </summary>
        public static readonly DirectProperty<TextBlockWithLabel, string> TextProperty =
            AvaloniaProperty.RegisterDirect<TextBlockWithLabel, string>(
                nameof(Text),
                o => o.Text,
                (o, v) => o.Text = v);

        /// <summary>
        /// Gets or sets text text
        /// </summary>
        public string Text {
            get { return _text; }
            set {
                if (SetAndRaise(TextProperty, ref _text, value))
                    TextRun.Text = value;
            }
        }
#endregion Text
    }
}
