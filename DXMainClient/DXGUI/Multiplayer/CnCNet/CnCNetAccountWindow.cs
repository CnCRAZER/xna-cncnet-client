#nullable enable

using System;
using System.Threading.Tasks;

using ClientGUI;

using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;

using Rampastring.XNAUI;
using Rampastring.XNAUI.Input;
using Rampastring.XNAUI.XNAControls;

namespace DTAClient.DXGUI.Multiplayer.CnCNet
{
    /// <summary>What the windows for logging in to a CnCNet account have in common.</summary>
    public abstract class CnCNetAccountWindow(WindowManager windowManager) : XNAWindow(windowManager)
    {
        protected const int MARGIN = 12;
        protected const int BUTTON_WIDTH = 92;

        protected XNALabel lblError = null!;

        public override void Initialize()
        {
            BackgroundTexture = AssetLoader.LoadTextureUncached("logindialogbg.png");

            base.Initialize();
            CenterOnParent();
            Keyboard.OnKeyPressed += Keyboard_OnKeyPressed;
        }

        public void ShowError(string message)
            => lblError.Text = Renderer.FixText(message, lblError.FontIndex, Width - lblError.X * 2).Text;

        protected abstract void OnKeyPressed(Keys key);

        /// <summary>Adds a label, in the horizontal center if it has no X position.</summary>
        protected XNALabel AddLabel(string name, string text, int y, int? x = null)
        {
            var label = new XNALabel(WindowManager) { Name = name, FontIndex = 1, Text = text };
            AddChild(label);
            label.X = x ?? (Width - label.Width) / 2;
            label.Y = y;

            return label;
        }

        /// <summary>Adds a button at the bottom of the window.</summary>
        protected XNAClientButton AddButton(string name, string text, int x, Action onLeftClick, int width = BUTTON_WIDTH)
        {
            var button = new XNAClientButton(WindowManager) { Name = name, Text = text, ClientRectangle = new Rectangle(x, Height - 35, width, 23) };
            button.LeftClick += (_, _) => onLeftClick();
            AddChild(button);

            return button;
        }

        protected void Close(EventHandler? nextStep)
        {
            Disable();
            nextStep?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>Sends a request in the background, and then tells the UI thread whether it succeeded.</summary>
        protected void SendRequest(Func<Task<bool>> request, Action<bool> onFinished)
            => Task.Run(async () => AddCallback(onFinished, await request()));

        private void Keyboard_OnKeyPressed(object? sender, KeyPressEventArgs e)
        {
            if (AppliesToSelfAndAllParents(control => control.Enabled))
                OnKeyPressed(e.PressedKey);
        }
    }
}
