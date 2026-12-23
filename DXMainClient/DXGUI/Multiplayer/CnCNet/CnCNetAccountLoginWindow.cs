#nullable enable

using System;

using ClientCore.Extensions;

using ClientGUI;

using DTAClient.Domain.Multiplayer.CnCNet;

using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

using Rampastring.XNAUI;
using Rampastring.XNAUI.XNAControls;

namespace DTAClient.DXGUI.Multiplayer.CnCNet
{
    public class CnCNetAccountLoginWindow(WindowManager windowManager) : CnCNetAccountWindow(windowManager)
    {
        public event EventHandler? Cancel;
        public event EventHandler? LoginSuccess;
        public event EventHandler? Register;

        private XNATextBox tbPlayerEmail = null!;
        private XNAPasswordBox tbPlayerPassword = null!;
        private XNAClientCheckBox chkStayLoggedIn = null!;
        private XNAClientButton btnLogin = null!;
        private XNAClientButton btnCancel = null!;
        private XNAClientButton btnRegister = null!;

        public override void Initialize()
        {
            Name = nameof(CnCNetAccountLoginWindow);
            ClientRectangle = new Rectangle(0, 0, 350, 230);

            tbPlayerEmail = new XNATextBox(WindowManager) { Name = "tbPlayerEmail", ClientRectangle = new Rectangle(100, 50, 200, 19) };
            tbPlayerPassword = new XNAPasswordBox(WindowManager) { Name = "tbPlayerPassword", ClientRectangle = new Rectangle(100, 85, 200, 19) };

            // This window only exists in the CnCNet API flow, so the checkbox is always available
            chkStayLoggedIn = new XNAClientCheckBox(WindowManager)
            {
                Name = "chkStayLoggedIn",
                ClientRectangle = new Rectangle(100, 113, 200, 18),
                Text = "Stay Logged In".L10N("Client:CnCNet:StayLoggedInCheckBox"),
                Checked = true
            };

            AddChild(tbPlayerEmail);
            AddChild(tbPlayerPassword);
            AddChild(chkStayLoggedIn);
            AddLabel("lblWindowTitle", "LOGIN TO CNCNET".L10N("Client:CnCNet:LoginToCnCNetTitle"), MARGIN);
            AddLabel("lblPlayerEmail", "Email:".L10N("Client:CnCNet:EmailLabel"), 51, MARGIN);
            AddLabel("lblPlayerPassword", "Password:".L10N("Client:CnCNet:PasswordLabel"), 85, MARGIN);
            btnLogin = AddButton("btnLogin", "Login".L10N("Client:CnCNet:LoginButton"), MARGIN, LogIn);
            btnCancel = AddButton("btnCancel", "Cancel".L10N("Client:Main:ButtonCancel"), Width - 104, () => Close(Cancel));
            btnRegister = AddButton("btnRegister", "Register".L10N("Client:CnCNet:RegisterButton"), (Width - BUTTON_WIDTH) / 2, () => Close(Register));
            lblError = AddLabel("lblError", string.Empty, 138, MARGIN);
            lblError.TextColor = Color.Red;

            base.Initialize();
        }

        protected override void OnKeyPressed(Keys key)
        {
            if (key == Keys.Enter)
                LogIn();
            else if (key == Keys.Tab)
                WindowManager.SelectedControl = tbPlayerEmail.IsActive ? tbPlayerPassword : tbPlayerEmail;
        }

        private void LogIn()
        {
            if (!btnLogin.Enabled)
                return;

            // Capture credentials before switching to the background thread
            string email = tbPlayerEmail.Text;
            string password = tbPlayerPassword.Password;
            bool stayLoggedIn = chkStayLoggedIn.Checked;

            if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
            {
                lblError.Text = "Email and password are required.".L10N("Client:CnCNet:LoginFieldsRequired");
                return;
            }

            // Prevents re-entrant clicks
            btnLogin.Enabled = false;
            btnCancel.AllowClick = btnRegister.AllowClick = false;
            lblError.Text = string.Empty;

            SendRequest(() => CnCNetAPI.Instance.LoginAsync(email, password, stayLoggedIn), success =>
            {
                btnLogin.Enabled = true;
                btnCancel.AllowClick = btnRegister.AllowClick = true;

                if (!success)
                {
                    ShowError(CnCNetAPI.Instance.ErrorMessage ?? "Login failed.".L10N("Client:CnCNet:LoginFailed"));
                    return;
                }

                tbPlayerPassword.Password = string.Empty;
                Close(LoginSuccess);
            });
        }
    }
}
