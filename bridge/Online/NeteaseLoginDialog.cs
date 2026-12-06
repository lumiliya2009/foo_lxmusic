using System;
using System.Drawing;
using System.Threading.Tasks;
using System.Windows.Forms;
using QRCoder;

namespace LxMusic.Bridge.Online
{
    internal sealed class NeteaseLoginDialog : Form
    {
        private readonly OnlineAccountStore _accounts;
        private readonly PictureBox _picture = new PictureBox { Dock = DockStyle.Fill, SizeMode = PictureBoxSizeMode.Zoom,
            AccessibleName = "网易云音乐登录二维码" };
        private readonly Label _status = new Label { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleCenter };
        private readonly Button _refresh = new Button { Text = "刷新二维码", AutoSize = true };
        private readonly Timer _timer = new Timer { Interval = 2000 };
        private OnlineHttpRequestHandle _request;
        private string _key;
        private DateTime _expires;
        private bool _closed;

        internal NeteaseLoginDialog(OnlineAccountStore accounts)
        {
            _accounts = accounts;
            Text = "网易云音乐扫码登录";
            Font = new Font("Microsoft YaHei UI", 10);
            AutoScaleMode = AutoScaleMode.Dpi;
            ClientSize = new Size(360, 440);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterParent;
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 4 };
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 62));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
            layout.Controls.Add(new Label { Text = "请用网易云音乐 App 扫码并确认登录", AutoSize = true, Anchor = AnchorStyles.None }, 0, 0);
            layout.Controls.Add(_picture, 0, 1);
            layout.Controls.Add(_status, 0, 2);
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
            var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.Add(cancel);
            buttons.Controls.Add(_refresh);
            layout.Controls.Add(buttons, 0, 3);
            Controls.Add(layout);
            CancelButton = cancel;
            _refresh.Click += async (sender, args) => await RefreshCode();
            _timer.Tick += async (sender, args) => await Poll();
            Shown += async (sender, args) => await RefreshCode();
            FormClosing += (sender, args) => { _closed = true; _timer.Stop(); _request?.Cancel(); };
        }

        private async Task RefreshCode()
        {
            _timer.Stop();
            _refresh.Enabled = false;
            _key = null;
            _request?.Cancel();
            var request = _request = new OnlineHttpRequestHandle();
            _picture.Image?.Dispose();
            _picture.Image = null;
            _status.Text = "正在获取二维码…";
            try
            {
                var key = await Task.Run(() => NeteaseAccountApi.BeginLogin(request));
                if (_closed) return;
                _picture.Image = QrImage(NeteaseAccountApi.QrUrl(key));
                _key = key;
                _expires = DateTime.UtcNow.AddMinutes(5);
                _status.Text = "等待扫码；请在手机上确认授权。";
                _timer.Start();
            }
            catch (Exception) { if (!_closed) _status.Text = "获取二维码失败，请检查网络后刷新。"; }
            finally { if (!_closed) _refresh.Enabled = true; }
        }

        private async Task Poll()
        {
            _timer.Stop();
            _refresh.Enabled = false;
            var keepPolling = true;
            try
            {
                if (DateTime.UtcNow >= _expires)
                {
                    _status.Text = "二维码已过期，请刷新二维码。";
                    keepPolling = false;
                    return;
                }
                var request = _request;
                var state = await Task.Run(() => NeteaseAccountApi.PollLogin(_key, request));
                if (_closed) return;
                switch (state.Code)
                {
                    case 801: _status.Text = "等待扫码；请在手机上确认授权。"; break;
                    case 802: _status.Text = "已扫码，请在网易云音乐 App 中确认登录。"; break;
                    case 803:
                        keepPolling = false;
                        _status.Text = "正在保存登录信息…";
                        await Task.Run(() => NeteaseAccountApi.SaveLogin(state, _accounts, null, request));
                        if (_closed) return;
                        DialogResult = DialogResult.OK;
                        Close();
                        break;
                    case 800:
                        keepPolling = false;
                        _status.Text = "二维码已过期，请刷新二维码。";
                        break;
                    default:
                        keepPolling = false;
                        _status.Text = "网易云音乐返回了异常状态（" + state.Code + "），请刷新二维码后重试。";
                        break;
                }
            }
            catch (Exception)
            {
                if (!_closed) _status.Text = "检查登录或保存账号失败，请刷新二维码重试；原有账号会保留。";
                keepPolling = false;
            }
            finally
            {
                if (!_closed)
                {
                    _refresh.Enabled = true;
                    if (keepPolling) _timer.Start();
                }
            }
        }

        internal static Bitmap QrImage(string content)
        {
            using (var generator = new QRCodeGenerator())
            using (var data = generator.CreateQrCode(content, QRCodeGenerator.ECCLevel.M))
            using (var code = new QRCode(data))
                return code.GetGraphic(10, Color.Black, Color.White, true);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _closed = true;
                _request?.Cancel();
                _timer.Dispose();
                _picture.Image?.Dispose();
            }
            base.Dispose(disposing);
        }

        internal sealed class WindowOwner : IWin32Window
        {
            internal WindowOwner(IntPtr handle) { Handle = handle; }
            public IntPtr Handle { get; }
        }
    }
}
