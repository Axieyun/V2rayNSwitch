using System;
using System.Drawing;
using System.Windows.Forms;

namespace V2rayNSwitch
{
    /// <summary>
    /// 文档查看窗口 —— 教程和 IPv6 说明共用同一个窗体。
    ///
    /// 原来 Tutorial.cs 和 Ipv6Doc.cs 各写了一套完全相同的窗体代码
    /// （RichTextBox + 另存为 + 复制全文 + 关闭），约 88 行 × 2。
    /// 抽到这里之后，两边只需要提供「标题」和「正文」。
    ///
    /// 顺带修的原实现问题：
    ///   · 尺寸写死 860×740，小屏会超出屏幕（现在按屏幕可用区域收敛）
    ///   · 字体写死 Consolas 9.5，在 125% DPI 下偏小（现在用 _dpiScale 换算）
    ///   · 「另存为」只写内容不写标题，存出来的文件不知道是哪个文档
    /// </summary>
    internal static class DocViewer
    {
        public static void Show(Form owner, string title, string content, string suggestedFileName)
        {
            var dlg = new Form
            {
                Text = title,
                StartPosition = FormStartPosition.CenterParent,
                BackColor = Skin.Cur.Bg0,
                ForeColor = Skin.Cur.TextPrimary,
                Font = Fonts.Body,
                ShowInTaskbar = false,
                MaximizeBox = true,
                MinimumSize = new Size(560, 400),
            };

            // 按屏幕可用区域收敛尺寸，不要写死
            var wa = Screen.PrimaryScreen.WorkingArea;
            dlg.Size = new Size(
                Math.Min(880, wa.Width - 80),
                Math.Min(760, wa.Height - 80));

            int pad = 12;
            int btnH = 28;

            var box = new RichTextBox
            {
                Text = content,
                Location = new Point(pad, pad),
                Size = new Size(dlg.ClientSize.Width - pad * 2,
                                dlg.ClientSize.Height - pad * 2 - btnH - 8),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                BackColor = Skin.Cur.Bg1,
                ForeColor = Skin.Cur.TextPrimary,
                Font = Fonts.Mono,
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                ScrollBars = RichTextBoxScrollBars.Vertical,
                DetectUrls = false,
                WordWrap = false,
            };

            int by = dlg.ClientSize.Height - btnH - pad;

            var btnClose = UI.Button("关闭", dlg.ClientSize.Width - pad - 88, by, 88, btnH);
            btnClose.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnClose.Click += (s, e) => dlg.Close();

            var btnCopy = UI.Button("复制全文", dlg.ClientSize.Width - pad - 88 - 104, by, 96, btnH);
            btnCopy.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnCopy.Click += (s, e) =>
            {
                if (CopyToClipboard(content))
                    MessageBox.Show("已复制到剪贴板。", "完成",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
            };

            var btnSave = UI.Button("另存为", dlg.ClientSize.Width - pad - 88 - 104 - 104, by, 96, btnH);
            btnSave.Anchor = AnchorStyles.Bottom | AnchorStyles.Right;
            btnSave.Click += (s, e) => SaveAs(dlg, title, content, suggestedFileName);

            dlg.Controls.Add(box);
            dlg.Controls.Add(btnCopy);
            dlg.Controls.Add(btnSave);
            dlg.Controls.Add(btnClose);

            dlg.ShowDialog(owner);
        }

        static bool CopyToClipboard(string text)
        {
            try { Clipboard.SetText(text); return true; }
            catch (Exception ex)
            {
                MessageBox.Show("复制失败：" + ex.Message, "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return false;
            }
        }

        static void SaveAs(Form owner, string title, string content, string suggestedFileName)
        {
            try
            {
                using (var sfd = new SaveFileDialog
                {
                    FileName = suggestedFileName,
                    Filter = "文本文件|*.txt|所有文件|*.*",
                    Title = "保存「" + title + "」",
                })
                {
                    if (sfd.ShowDialog(owner) != DialogResult.OK) return;

                    // 加上标题头，这样存出来的文件知道自己是什么
                    var text = title + "\r\n" + new string('=', title.Length * 2) + "\r\n\r\n" +
                               content.Replace("\r\n", "\n").Replace("\n", "\r\n");

                    // UTF-8 with BOM：不带 BOM 的话记事本会按 GBK 打开，中文乱码
                    System.IO.File.WriteAllText(sfd.FileName, text, new System.Text.UTF8Encoding(true));

                    MessageBox.Show("已保存到：\n" + sfd.FileName, "完成",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("保存失败：" + ex.Message, "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
    }
}
