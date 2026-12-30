namespace ModularAudience.Forms
{
    partial class LogWindow
    {
        /// <summary>
        /// Required designer variable.
        /// </summary>
        private System.ComponentModel.IContainer components = null;

        /// <summary>
        /// Clean up any resources being used.
        /// </summary>
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _logZoom?.Dispose();
                _logZoom = null;
                components?.Dispose();
            }
            base.Dispose(disposing);
        }

        #region Windows Form Designer generated code

        /// <summary>
        /// Required method for Designer support - do not modify
        /// the contents of this method with the code editor.
        /// </summary>
        private void InitializeComponent()
        {
            components = new System.ComponentModel.Container();
            listBox_log = new ListBox();
            SuspendLayout();
            // 
            // listBox_log
            // 
            listBox_log.Dock = DockStyle.Fill;
            listBox_log.Font = new Font("Bahnschrift Light SemiCondensed", 8.25F, FontStyle.Regular, GraphicsUnit.Point, 0);
            listBox_log.FormattingEnabled = true;
            listBox_log.HorizontalScrollbar = true;
            listBox_log.Location = new Point(0, 0);
            listBox_log.Name = "listBox_log";
            listBox_log.Size = new Size(420, 360);
            listBox_log.TabIndex = 0;
            listBox_log.TabStop = false;
            listBox_log.MouseClick += listBox_log_Click;
            listBox_log.DoubleClick += listBox_log_DoubleClick;
            // 
            // LogWindow
            // 
            AutoScaleDimensions = new SizeF(7F, 15F);
            AutoScaleMode = AutoScaleMode.Font;
            ClientSize = new Size(420, 360);
            Controls.Add(listBox_log);
            MinimumSize = new Size(220, 120);
            Name = "LogWindow";
            StartPosition = FormStartPosition.Manual;
            Text = "Logs";
            ResumeLayout(false);
        }

        #endregion

        private ListBox listBox_log;
    }
}
