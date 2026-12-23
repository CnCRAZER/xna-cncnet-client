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
    public class CnCNetAccountRegisterWindow(WindowManager windowManager) : CnCNetAccountWindow(windowManager)
    {
        public event EventHandler? Cancel;

        /// <summary>Raised when the user has a new account and is logged in to it, but doesn't have a nickname yet.</summary>
        public event EventHandler? AccountCreated;

        public string Nickname => tbNickname.Text.Trim();

        private XNATextBox tbNickname = null!;
        private XNATextBox tbEmail = null!;
        private XNAPasswordBox tbPassword = null!;
        private XNAPasswordBox tbRepeatPassword = null!;
        private XNAClientCheckBox chkTerms = null!;
        private XNAClientButton btnCreate = null!;
        private XNAClientButton btnCancel = null!;

        public override void Initialize()
        {
            Name = nameof(CnCNetAccountRegisterWindow);
            ClientRectangle = new Rectangle(0, 0, 400, 330);

            AddLabel("lblWindowTitle", "CREATE A CNCNET ACCOUNT".L10N("Client:CnCNet:CreateAccountTitle"), MARGIN);
            tbNickname = AddTextBox(CreateNicknameBox("tbNickname"), "Nickname:".L10N("Client:CnCNet:NicknameLabel"), 50);
            tbEmail = AddTextBox(new XNATextBox(WindowManager) { Name = "tbEmail" }, "Email:".L10N("Client:CnCNet:EmailLabel"), 80);
            tbPassword = AddTextBox(new XNAPasswordBox(WindowManager) { Name = "tbPassword" }, "Password:".L10N("Client:CnCNet:PasswordLabel"), 110);
            tbRepeatPassword = AddTextBox(new XNAPasswordBox(WindowManager) { Name = "tbRepeatPassword" },
                "Repeat password:".L10N("Client:CnCNet:RepeatPasswordLabel"), 140);

            tbNickname.NextControl = tbPassword.PreviousControl = tbEmail;
            tbEmail.NextControl = tbRepeatPassword.PreviousControl = tbPassword;
            tbPassword.NextControl = tbNickname.PreviousControl = tbRepeatPassword;
            tbRepeatPassword.NextControl = tbEmail.PreviousControl = tbNickname;

            chkTerms = new XNAClientCheckBox(WindowManager)
            {
                Name = "chkTerms",
                ClientRectangle = new Rectangle(MARGIN, 172, 200, 18),
                Text = "I agree to the CnCNet terms and community rules".L10N("Client:CnCNet:AgreeToTermsCheckBox")
            };

            AddChild(chkTerms);
            AddLink("lnkTerms", "Terms & Conditions".L10N("Client:CnCNet:TermsLink"), "https://cncnet.org/terms-and-conditions", 34, 197);
            AddLink("lnkRules", "Community Rules".L10N("Client:CnCNet:CommunityRulesLink"), "https://cncnet.org/community-guidelines-and-rules", 200, 197);
            AddLink("lnkWebsite", "Register on the website instead".L10N("Client:CnCNet:RegisterOnWebsiteLink"), CnCNetAPI.RegisterUrl, 34, 219);

            lblError = AddLabel("lblError", string.Empty, 246, MARGIN);
            lblError.TextColor = Color.Red;
            btnCreate = AddButton("btnCreate", "Create Account".L10N("Client:CnCNet:CreateAccountButton"), MARGIN, CreateAccount, 133);
            btnCancel = AddButton("btnCancel", "Cancel".L10N("Client:Main:ButtonCancel"), Width - 104, () => Close(Cancel));

            base.Initialize();
        }

        protected override void OnKeyPressed(Keys key)
        {
            if (key == Keys.Enter)
                CreateAccount();
        }

        private T AddTextBox<T>(T textBox, string label, int y) where T : XNATextBox
        {
            textBox.ClientRectangle = new Rectangle(150, y, 230, 19);
            AddChild(textBox);
            AddLabel("lbl" + textBox.Name.Substring(2), label, y + 1, MARGIN);

            return textBox;
        }

        private void AddLink(string name, string text, string url, int x, int y)
            => AddChild(new XNAClientLinkLabel(WindowManager) { Name = name, FontIndex = 1, Text = text, URL = url, X = x, Y = y });

        private void CreateAccount()
        {
            if (!btnCreate.AllowClick || !CheckNickname(Nickname, CnCNetAPI.MIN_NICKNAME_LENGTH))
                return;

            // Capture the input before switching to the background thread
            string nickname = Nickname;
            string email = tbEmail.Text.Trim();
            string password = tbPassword.Password;

            if (email.Length == 0 || password.Length == 0)
            {
                ShowError("Email and password are required.".L10N("Client:CnCNet:LoginFieldsRequired"));
                return;
            }

            if (password != tbRepeatPassword.Password)
            {
                ShowError("The two passwords are not the same.".L10N("Client:CnCNet:PasswordsDiffer"));
                return;
            }

            if (!chkTerms.Checked)
            {
                ShowError("You have to agree to the terms and the community rules.".L10N("Client:CnCNet:TermsRequired"));
                return;
            }

            lblError.Text = string.Empty;
            btnCreate.AllowClick = btnCancel.AllowClick = false;

            SendRequest(() => CnCNetAPI.Instance.RegisterAsync(nickname, email, password), success =>
            {
                btnCreate.AllowClick = btnCancel.AllowClick = true;

                if (!success)
                {
                    ShowError(CnCNetAPI.Instance.ErrorMessage ?? "Failed to create the account.".L10N("Client:CnCNet:CreateAccountFailed"));
                    return;
                }

                tbPassword.Password = tbRepeatPassword.Password = string.Empty;
                Close(AccountCreated);

                XNAMessageBox.Show(WindowManager, "Account created".L10N("Client:CnCNet:AccountCreatedTitle"),
                    "You can use your new CnCNet account in the lobby right away.\n\nTo play ranked matches, confirm your email address with the link that CnCNet sends you."
                        .L10N("Client:CnCNet:AccountCreatedText"));
            });
        }
    }
}
