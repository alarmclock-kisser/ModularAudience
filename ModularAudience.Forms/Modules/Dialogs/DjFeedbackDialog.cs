using ModularAudience.Llama.Dj;
using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;

namespace ModularAudience.Forms.Modules.Dialogs;

/// <summary>Shows the model's feedback in a Copilot-pasteable form and exports it to disk.</summary>
internal sealed class DjFeedbackDialog : Form
{
    private readonly TextBox _text = new()
    {
        Multiline = true,
        ReadOnly = true,
        Dock = DockStyle.Fill,
        ScrollBars = ScrollBars.Vertical,
        Font = new System.Drawing.Font("Consolas", 9f)
    };

    public DjFeedbackDialog()
    {
        this.Text = "DJ agent feedback (Copilot export)";
        this.StartPosition = FormStartPosition.CenterParent;
        this.ClientSize = new System.Drawing.Size(760, 620);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft };
        var close = new Button { Text = "Close", Width = 80, DialogResult = DialogResult.OK };
        var open = new Button { Text = "Open .md", Width = 90 };
        var copy = new Button { Text = "Copy for Copilot", Width = 130 };
        var refresh = new Button { Text = "Refresh", Width = 80 };
        copy.Click += (_, _) =>
        {
            try { Clipboard.SetText(this._text.Text); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Clipboard", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        open.Click += (_, _) =>
        {
            try
            {
                DjAgentFeedbackLog.WriteMarkdown();
                if (File.Exists(DjAgentFeedbackLog.MarkdownPath))
                    Process.Start(new ProcessStartInfo(DjAgentFeedbackLog.MarkdownPath) { UseShellExecute = true });
            }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Open", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        };
        refresh.Click += (_, _) => this.RefreshText();
        buttons.Controls.Add(close);
        buttons.Controls.Add(open);
        buttons.Controls.Add(copy);
        buttons.Controls.Add(refresh);
        this.Controls.Add(this._text);
        this.Controls.Add(buttons);
        this.RefreshText();
    }

    private void RefreshText()
    {
        this._text.Text = DjAgentFeedbackLog.ExportForCopilot();
        DjAgentFeedbackLog.WriteMarkdown();
    }
}
