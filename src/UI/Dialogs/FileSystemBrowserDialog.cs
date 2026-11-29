using System;
using System.Drawing;
using System.Windows.Forms;
using WinParted.Core;
using WinParted.Models;

namespace WinParted.UI.Dialogs
{
    /// <summary>
    /// Modal full-window host wrapping <see cref="IntegratedFileSystemExplorerControl"/> for strictly
    /// read-only browsing and streaming export of supported foreign filesystems.
    /// </summary>
    public class FileSystemBrowserDialog : Form
    {
        private readonly IntegratedFileSystemExplorerControl _explorer;

        public FileSystemBrowserDialog(DiskInfo disk, PartitionEntry partition, MountedReadOnlyVolume volume)
        {
            Text = string.Format("Foreign Filesystem Explorer (Read-Only) — {0} ({1})",
                volume.MountPath, FileSystemColors.GetDisplayName(volume.FileSystem));
            Size = new Size(1262, 780);
            MinimumSize = new Size(ThemeManager.F987, ThemeManager.F610);
            StartPosition = FormStartPosition.CenterParent;
            Font = new Font("Segoe UI", 9f);

            _explorer = new IntegratedFileSystemExplorerControl
            {
                Dock = DockStyle.Fill
            };
            _explorer.BindPartition(disk, partition, volume, false);

            var bottomBar = new Panel
            {
                Dock = DockStyle.Bottom,
                Height = ThemeManager.F55,
                Padding = new Padding(ThemeManager.F21, ThemeManager.F8, ThemeManager.F21, ThemeManager.F8),
                Tag = "ElevatedPanel"
            };
            var lblHint = new Label
            {
                Dock = DockStyle.Fill,
                Font = new Font("Segoe UI", 8.8f),
                Text = "Strictly Read-Only mount. Files stream in 4 MiB chunks with native Zstd, LZFSE, LZVN, LZO1X, and Zlib decompression.",
                TextAlign = ContentAlignment.MiddleLeft
            };
            var spacer = new Panel
            {
                Dock = DockStyle.Right,
                Width = ThemeManager.F13,
                Tag = "ElevatedPanel"
            };
            var btnClose = new Button
            {
                Dock = DockStyle.Right,
                Width = ThemeManager.F89,
                Height = ThemeManager.F34,
                Text = "Close",
                Tag = "TonalButton",
                DialogResult = DialogResult.Cancel
            };
            bottomBar.Controls.Add(lblHint);
            bottomBar.Controls.Add(spacer);
            bottomBar.Controls.Add(btnClose);

            Controls.Add(_explorer);
            Controls.Add(bottomBar);
            CancelButton = btnClose;

            FormClosing += delegate(object s, FormClosingEventArgs e)
            {
                if (_explorer != null && _explorer.IsExportInProgress)
                {
                    e.Cancel = true;
                    var dr = MessageBox.Show(
                        this,
                        "A file export to the Windows host is currently running.\n\nCancel the active export?",
                        "Export In Progress",
                        MessageBoxButtons.YesNo,
                        MessageBoxIcon.Warning);
                    if (dr == DialogResult.Yes)
                        _explorer.RequestCancelExport();
                }
            };

            EventHandler onThemeChanged = delegate(object s, EventArgs e)
            {
                if (!IsDisposed)
                    ThemeManager.ApplyTheme(this);
            };
            ThemeManager.ThemeChanged += onThemeChanged;
            FormClosed += delegate(object s, FormClosedEventArgs e) { ThemeManager.ThemeChanged -= onThemeChanged; };

            ThemeManager.ApplyTheme(this);
        }
    }
}
