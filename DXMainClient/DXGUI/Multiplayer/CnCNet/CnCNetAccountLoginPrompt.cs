using ClientCore.Extensions;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Rampastring.XNAUI;
using System;

#nullable enable

namespace DTAClient.DXGUI.Multiplayer.CnCNet
{
    public class CnCNetAccountLoginPrompt(WindowManager windowManager) : CnCNetAccountWindow(windowManager)
    {
        public event EventHandler? ConnectAsGuest;
        public event EventHandler? ConnectWithAccount;

        public override void Initialize()
        {
            Name = nameof(CnCNetAccountLoginPrompt);
            ClientRectangle = new Rectangle(0, 0, 350, 150);

            AddLabel("lblWindowTitle", "CONNECT TO CNCNET".L10N("Client:CnCNet:ConnectToCnCNetTitle"), MARGIN);
            AddLabel("lblWindowDescription", "Choose how you would like to connect to CnCNet".L10N("Client:CnCNet:ConnectToCnCNetDescription"), 50);

            AddButton("btnConnectAsGuest", "As a Guest".L10N("Client:CnCNet:ConnectAsGuest"),
                MARGIN, () => Close(ConnectAsGuest), 133);

            AddButton("btnLoginWithAccount", "With my Account".L10N("Client:CnCNet:ConnectWithAccount"),
                Width - 140, () => Close(ConnectWithAccount), 133);

            base.Initialize();
        }

        protected override void OnKeyPressed(Keys key)
        {
            if (key == Keys.Enter)
                Close(ConnectAsGuest);
        }
    }
}
