using ModularAudience.Llama.Dj;
using System;
using System.Linq;
using System.Windows.Forms;

namespace ModularAudience.Forms.Modules.Dialogs;

/// <summary>
/// UI for the in-process MCP registry. Only enabled tools are discoverable by the LLM,
/// so the model is not overwhelmed by schemas it never uses. Changes persist immediately on Save.
/// </summary>
internal sealed class DjMcpToolsDialog : Form
{
    private readonly DjMcpRegistry _registry;
    private readonly TextBox _filter = new() { Dock = DockStyle.Top, PlaceholderText = "Filter tools..." };
    private readonly CheckedListBox _list = new() { Dock = DockStyle.Fill, CheckOnClick = true };
    private readonly Label _hint = new()
    {
        Dock = DockStyle.Bottom,
        AutoSize = false,
        Height = 42,
        Text = "Core tools (q, mcp, help, describe_tool) stay enabled. Save writes %AppData%\\ModularAudience\\LlmDj\\mcp-tools.json."
    };

    public DjMcpToolsDialog(DjMcpRegistry registry)
    {
        this._registry = registry;
        this.Text = "DJ MCP tools";
        this.StartPosition = FormStartPosition.CenterParent;
        this.ClientSize = new System.Drawing.Size(520, 520);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft };
        var save = new Button { Text = "Save", Width = 80, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "Cancel", Width = 80, DialogResult = DialogResult.Cancel };
        var all = new Button { Text = "All", Width = 70 };
        var none = new Button { Text = "None", Width = 70 };
        save.Click += (_, _) => this.Save();
        all.Click += (_, _) => this.SetAll(true);
        none.Click += (_, _) => this.SetAll(false);
        buttons.Controls.Add(save);
        buttons.Controls.Add(cancel);
        buttons.Controls.Add(none);
        buttons.Controls.Add(all);

        this._filter.TextChanged += (_, _) => this.RefreshList();
        this.Controls.Add(this._list);
        this.Controls.Add(this._filter);
        this.Controls.Add(this._hint);
        this.Controls.Add(buttons);
        this.RefreshList();
    }

    private void RefreshList()
    {
        string needle = this._filter.Text.Trim();
        this._list.Items.Clear();
        foreach (DjToolDefinition tool in this._registry.AllTools)
        {
            if (needle.Length > 0 &&
                !tool.Name.Contains(needle, StringComparison.OrdinalIgnoreCase) &&
                !tool.Description.Contains(needle, StringComparison.OrdinalIgnoreCase)) continue;
            int index = this._list.Items.Add($"{tool.Name} — {Short(tool.Description)}");
            this._list.SetItemChecked(index, this._registry.IsEnabled(tool.Name));
            if (this._registry.IsCore(tool.Name)) this._list.SetItemCheckState(index, CheckState.Indeterminate);
        }
    }

    private void SetAll(bool enabled)
    {
        for (int i = 0; i < this._list.Items.Count; i++)
        {
            string name = this.ToolName(i);
            if (this._registry.IsCore(name)) continue;
            this._list.SetItemChecked(i, enabled);
        }
    }

    private void Save()
    {
        foreach (DjToolDefinition tool in this._registry.AllTools)
        {
            if (this._registry.IsCore(tool.Name)) continue;
            int index = this.FindTool(tool.Name);
            if (index >= 0) this._registry.SetEnabled(tool.Name, this._list.GetItemChecked(index));
        }
        this._registry.Save();
    }

    private int FindTool(string name)
    {
        for (int i = 0; i < this._list.Items.Count; i++)
            if (this.ToolName(i).Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private string ToolName(int index)
    {
        string text = this._list.Items[index].ToString() ?? "";
        int dash = text.IndexOf(" — ", StringComparison.Ordinal);
        return dash > 0 ? text[..dash] : text;
    }

    private static string Short(string text) => text.Length > 90 ? text[..90] + "…" : text;
}
