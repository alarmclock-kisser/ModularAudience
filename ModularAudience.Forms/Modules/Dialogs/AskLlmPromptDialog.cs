using ModularAudience.Audio;

namespace ModularAudience.Forms.Modules.Dialogs
{
    /// <summary>
    /// Asks for the natural-language question that is sent to the LLM together with the audio
    /// (e.g. "zerlege mit das Voicesample in einzelne Silben"). The LLM answers with exactly one
    /// JSON array of cut timings and names; the audio is then sliced accordingly.
    /// </summary>
    public sealed class AskLlmPromptDialog : Form
    {
        private const string DefaultQuestion = "Zerlege das Voice-Sample in einzelne Silben.";

        private readonly TextBox textBox_question;

        public string Question => textBox_question.Text.Trim();

        public AskLlmPromptDialog(string contextDescription)
        {
            this.Text = "Ask LLM";
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.StartPosition = FormStartPosition.CenterParent;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.ClientSize = new Size(560, 150);

            var label = new Label
            {
                Text = $"Question for the LLM (audio: {contextDescription}):",
                AutoSize = true,
                Location = new Point(12, 12)
            };

            textBox_question = new TextBox
            {
                Text = DefaultQuestion,
                Multiline = true,
                Location = new Point(12, 35),
                Size = new Size(536, 55),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };

            var button_ok = new Button { Text = "Send", DialogResult = DialogResult.OK, Location = new Point(380, 105), Size = new Size(75, 28) };
            var button_cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(465, 105), Size = new Size(75, 28) };
            var button_settings = new Button { Text = "Settings...", Location = new Point(12, 105), Size = new Size(90, 28) };
            button_settings.Click += (_, _) =>
            {
                var settings = AskLlmSettings.Load();
                using var dialog = new AskLlmSettingsDialog(settings);
                if (dialog.ShowDialog(this) == DialogResult.OK)
                {
                    LogManager.Log("Ask LLM settings updated.");
                }
            };

            this.Controls.Add(label);
            this.Controls.Add(textBox_question);
            this.Controls.Add(button_settings);
            this.Controls.Add(button_ok);
            this.Controls.Add(button_cancel);
            this.AcceptButton = button_ok;
            this.CancelButton = button_cancel;
        }
    }
}
