using ClientCore;
using ClientCore.Extensions;
using ClientGUI;
using DTAClient.Domain.Multiplayer.CnCNet;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Rampastring.XNAUI;
using Rampastring.XNAUI.XNAControls;
using System;
using System.Threading.Tasks;

#nullable enable

namespace DTAClient.DXGUI.Multiplayer.CnCNet
{
    public class CnCNetAccountManagerWindow(WindowManager windowManager) : CnCNetAccountWindow(windowManager)
    {
        public event EventHandler? Logout;
        public event EventHandler? Connect;

        /// <summary>Raised when the server no longer accepts the login, so the user has to log in again.</summary>
        public event EventHandler? LoginExpired;

        private XNADropDown ddAccounts = null!;
        private XNATextBox tbNewNickname = null!;
        private XNAClientButton btnCreate = null!;
        private XNALabel lblTitle = null!;
        private XNALabel lblAccounts = null!;
        private XNAClientButton btnConnect = null!;
        private XNAClientButton btnLogout = null!;

        private bool isRequestInProgress;

        public override void Initialize()
        {
            Name = nameof(CnCNetAccountManagerWindow);
            ClientRectangle = new Rectangle(0, 0, 400, 200);

            ddAccounts = new XNADropDown(WindowManager) { Name = "ddAccounts", ClientRectangle = new Rectangle(100, 50, 200, 19) };
            tbNewNickname = new XNATextBox(WindowManager)
            {
                Name = "tbNewNickname",
                ClientRectangle = new Rectangle(100, 50, 200, 21),
                MaximumTextLength = Math.Min(CnCNetAPI.MAX_NICKNAME_LENGTH, ClientConfiguration.Instance.MaxNameLength),
                IMEDisabled = true
            };

            AddChild(ddAccounts);
            AddChild(tbNewNickname);
            lblTitle = AddLabel("lblTitle", string.Empty, MARGIN, MARGIN);
            lblAccounts = AddLabel("lblAccounts", string.Empty, 51, MARGIN);
            btnConnect = AddButton("btnConnect", "Connect".L10N("Client:CnCNet:ConnectButton"), MARGIN, ConnectWithNickname);
            btnCreate = AddButton("btnCreate", "Create".L10N("Client:CnCNet:CreateButton"), MARGIN, CreateNickname);
            btnLogout = AddButton("btnLogout", "Logout".L10N("Client:CnCNet:LogoutButton"), Width - 104, LogOut);
            lblError = AddLabel("lblError", string.Empty, 80, MARGIN);
            lblError.FontIndex = 0;
            lblError.TextColor = Color.Red;
            SetMode(selectMode: true);

            base.Initialize();

            // AccountUpdated may fire on a background thread; marshal to the UI thread.
            CnCNetAPI.Instance.AccountUpdated += (_, _) => AddCallback(PopulateAccountList);
        }

        protected override void OnKeyPressed(Keys key)
        {
            if (key != Keys.Enter)
                return;

            if (btnCreate.Visible)
                CreateNickname();
            else
                ConnectWithNickname();
        }

        private void LogOut()
        {
            CnCNetAPI.Instance.Logout();
            Close(Logout);
        }

        private void ConnectWithNickname()
        {
            string? nickname = ddAccounts.SelectedItem?.Text;
            string defaultError = "Failed to activate nickname.".L10N("Client:CnCNet:ActivateNicknameFailed");

            SendNicknameRequest(nickname, 0, CnCNetAPI.Instance.ActivatePlayerAsync, defaultError, () =>
            {
                ProgramConstants.PLAYERNAME = nickname;
                UserINISettings.Instance.PlayerName.Value = ProgramConstants.PLAYERNAME;
                UserINISettings.Instance.SaveSettings();

                Close(Connect);
            });
        }

        private void CreateNickname()
            => SendNicknameRequest(tbNewNickname.Text.Trim(), CnCNetAPI.MIN_NICKNAME_LENGTH, CnCNetAPI.Instance.CreatePlayerAsync,
                "Failed to create nickname.".L10N("Client:CnCNet:CreateNicknameFailed"), () => tbNewNickname.Text = string.Empty);

        private void SendNicknameRequest(string? nickname, int minLength, Func<string, Task<bool>> request, string defaultError, Action onSuccess)
        {
            if (isRequestInProgress)
                return;

            lblError.Text = string.Empty;

            if (string.IsNullOrEmpty(nickname))
                return;

            if (NameValidator.IsNameValid(nickname, out string errorMessage) != NameValidationError.None)
            {
                ShowError(errorMessage);
                return;
            }

            if (nickname.Length < minLength)
            {
                ShowError(string.Format("Your nickname must have at least {0} characters.".L10N("Client:CnCNet:NicknameTooShort"), minLength));
                return;
            }

            SetRequestInProgress(true);

            SendRequest(() => request(nickname), success =>
            {
                SetRequestInProgress(false);

                if (success)
                    onSuccess();
                else if (CnCNetAPI.Instance.IsAuthed)
                    ShowError(CnCNetAPI.Instance.ErrorMessage ?? defaultError);
                else
                    Close(LoginExpired);
            });
        }

        private void SetRequestInProgress(bool inProgress)
        {
            isRequestInProgress = inProgress;
            btnConnect.AllowClick = !inProgress;
            btnCreate.AllowClick = !inProgress;
            btnLogout.AllowClick = !inProgress;
        }

        private void PopulateAccountList()
        {
            string? selectedNickname = ddAccounts.SelectedItem?.Text;
            ddAccounts.Items.Clear();
            CnCNetAPI.Instance.Accounts.ForEach(player => ddAccounts.AddItem(player.Username));

            bool hasAccounts = ddAccounts.Items.Count > 0;

            if (hasAccounts)
                ddAccounts.SelectedIndex = Math.Max(0, ddAccounts.Items.FindIndex(item => item.Text == selectedNickname));

            SetMode(hasAccounts);
        }

        private void SetMode(bool selectMode)
        {
            lblError.Text = string.Empty;

            // Select existing nickname mode
            SetVisible(ddAccounts, selectMode);
            SetVisible(btnConnect, selectMode);

            // Create new nickname mode
            SetVisible(tbNewNickname, !selectMode);
            SetVisible(btnCreate, !selectMode);

            lblTitle.Text = selectMode
                ? "YOUR NICKNAMES".L10N("Client:CnCNet:YourNicknamesTitle")
                : "CREATE A NICKNAME".L10N("Client:CnCNet:CreateNicknameTitle");

            lblAccounts.Text = selectMode
                ? "Nicknames:".L10N("Client:CnCNet:NicknamesLabel")
                : "Nickname:".L10N("Client:CnCNet:NicknameLabel");
        }

        private static void SetVisible(XNAControl control, bool visible)
        {
            control.Visible = visible;
            control.Enabled = visible;
        }
    }
}
