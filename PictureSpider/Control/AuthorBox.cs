using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using PictureSpider;

namespace PictureSpider
{
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    partial class AuthorBox : UserControl
    {
        private class SingleLineLabel : Label
        {
            protected override void OnPaint(PaintEventArgs e)
            {
                TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle,
                    Enabled ? ForeColor : SystemColors.GrayText,
                    TextFormatFlags.SingleLine | (UseMnemonic ? TextFormatFlags.Default : TextFormatFlags.NoPrefix));
            }
        }

        public event EventHandler AuthorModified;
        public string UserId
        {
            get => user is null?"":user.displayId;
            set => UpdateByUserId(value);
        }
        private BaseUser user = null;
        private BaseServer server;
        private ExplorerFileBase currentFile;
        private Boolean frozen = false;
        private static readonly Dictionary<CheckState, String> CheckState2Text = new Dictionary<CheckState, String> {
            { CheckState.Checked, "已关注" }, {  CheckState.Indeterminate, "已入列"  }, { CheckState.Unchecked, "未关注" } };

        public AuthorBox()
        {
            InitializeComponent();
            followCheckBox.CheckStateChanged += OnCheckedChange;
        }

        public void SetClient(BaseServer _server, ExplorerFileBase file = null)
        {
            server = _server;
            currentFile = file;
        }

        private void UpdateByUserId(string userId)
        {
            frozen = true;
            user = !string.IsNullOrEmpty(userId)&&server!=null ? server.GetUserById(userId, currentFile) : null;
            followCheckBox.Enabled = user != null && currentFile is not LocalSingleFile.ExplorerFile;
            followCheckBox.Visible = followCheckBox.Enabled;
            if(user!=null)
            {
                nameLabel.Text = string.IsNullOrEmpty(user.ModuleAbbreviation)
                    ? user.displayText : $"[{user.ModuleAbbreviation}] {user.displayText}";
                if (user.followStatus == UserFollowQueueStatus.Followed)
                    followCheckBox.CheckState = CheckState.Checked;
                else if (user.followStatus == UserFollowQueueStatus.Queued)
                    followCheckBox.CheckState = CheckState.Indeterminate;
                else
                    followCheckBox.CheckState = CheckState.Unchecked;
                followCheckBox.Text = CheckState2Text[followCheckBox.CheckState];
            }
            else
            {
                nameLabel.Text = "";
                followCheckBox.CheckState = CheckState.Unchecked;
                followCheckBox.Text = "";
            }
            frozen = false;
            Visible = user != null;
        }

        private async void OnCheckedChange(object sender, EventArgs e)
        {
            if (frozen||user==null||!followCheckBox.Enabled)
                return;
            followCheckBox.Text = CheckState2Text[followCheckBox.CheckState];
            if(user!=null)
            {
                user.followStatus = followCheckBox.CheckState switch
                {
                    CheckState.Checked => UserFollowQueueStatus.Followed,
                    CheckState.Indeterminate => UserFollowQueueStatus.Queued,
                    _ => UserFollowQueueStatus.None
                };
            }
            await server.SetUserFollowOrQueue(user);
            AuthorModified?.Invoke(this, EventArgs.Empty);
            await Task.CompletedTask;
        }
    }
}
