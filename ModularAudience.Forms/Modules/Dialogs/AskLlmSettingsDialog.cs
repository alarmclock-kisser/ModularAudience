namespace ModularAudience.Forms.Modules.Dialogs
{
    /// <summary>
    /// Small settings dialog for the "Ask LLM" feature (OpenAI-compatible endpoint,
    /// model and API key). Reuses <see cref="AskLlmSettings"/> persistence with DPAPI.
    /// </summary>
    public sealed class AskLlmSettingsDialog : Form
    {
        private readonly TextBox textBox_url;
        private readonly TextBox textBox_model;
        private readonly TextBox textBox_apiKey;
        private readonly Button button_ok;
        private readonly Button button_cancel;
        private readonly AskLlmSettings settings;

        public AskLlmSettingsDialog(AskLlmSettings settings)
        {
            this.settings = settings;
            this.Text = "Ask LLM Settings";
            this.FormBorderStyle = FormBorderStyle.FixedDialog;
            this.StartPosition = FormStartPosition.CenterParent;
            this.MaximizeBox = false;
            this.MinimizeBox = false;
            this.ClientSize = new Size(520, 190);

            var label_url = new Label { Text = "API URL:", AutoSize = true, Location = new Point(12, 18) };
            textBox_url = new TextBox
            {
                Text = settings.Url,
                Location = new Point(90, 15),
                Width = 410,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };

            var label_model = new Label { Text = "Model:", AutoSize = true, Location = new Point(12, 55) };
            textBox_model = new TextBox
            {
                Text = settings.Model,
                Location = new Point(90, 52),
                Width = 410,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };

            var label_apiKey = new Label { Text = "API Key:", AutoSize = true, Location = new Point(12, 92) };
            textBox_apiKey = new TextBox
            {
                Text = settings.ApiKey,
                UseSystemPasswordChar = true,
                Location = new Point(90, 89),
                Width = 370,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            var button_showKey = new Button
            {
                Text = "Show",
                Location = new Point(468, 87),
                Size = new Size(40, 25),
                Anchor = AnchorStyles.Top | AnchorStyles.Right
            };
            button_showKey.Click += (_, _) =>
            {
                textBox_apiKey.UseSystemPasswordChar = !textBox_apiKey.UseSystemPasswordChar;
                button_showKey.Text = textBox_apiKey.UseSystemPasswordChar ? "Show" : "Hide";
            };

            var hint = new Label
            {
                Text = "OpenAI-compatible endpoint (e.g. https://api.openai.com/v1). The key is stored DPAPI-protected.",
                AutoSize = false,
                Location = new Point(12, 120),
                Size = new Size(500, 18),
                ForeColor = SystemColors.GrayText,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };

            button_ok = new Button { Text = "OK", DialogResult = DialogResult.OK, Location = new Point(340, 150), Size = new Size(75, 28), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
            button_cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(425, 150), Size = new Size(75, 28), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };

            this.Controls.Add(label_url);
            this.Controls.Add(textBox_url);
            this.Controls.Add(label_model);
            this.Controls.Add(textBox_model);
            this.Controls.Add(label_apiKey);
            this.Controls.Add(textBox_apiKey);
            this.Controls.Add(button_showKey);
            this.Controls.Add(hint);
            this.Controls.Add(button_ok);
            this.Controls.Add(button_cancel);
            this.AcceptButton = button_ok;
            this.CancelButton = button_cancel;

            // Persist immediately on OK/Enter so the values are remembered without
            // the caller having to remember ApplyTo.
            button_ok.Click += (_, _) => ApplyTo(settings);
        }

        /// <summary>Applies the dialog values to the given settings instance and persists them.</summary>
        public void ApplyTo(AskLlmSettings settings)
        {
            settings.Url = textBox_url.Text.Trim();
            settings.Model = textBox_model.Text.Trim();
            settings.ApiKey = textBox_apiKey.Text.Trim();
            settings.Save();
        }
    }
}
