using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

using ClientCore.Extensions;

using ClientGUI;

using DTAClient.Domain.Multiplayer.CnCNet;
using DTAClient.Online;

using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;

using Rampastring.XNAUI;
using Rampastring.XNAUI.XNAControls;

using SixLabors.ImageSharp;

using Color = Microsoft.Xna.Framework.Color;
using Point = Microsoft.Xna.Framework.Point;
using Rectangle = Microsoft.Xna.Framework.Rectangle;

namespace DTAClient.DXGUI.Multiplayer
{
    /// <summary>
    /// A list box for listing the players in the CnCNet lobby.
    /// </summary>
    public class PlayerListBox : XNAListBox
    {
        private const int MARGIN = 2;
        private const int ACCOUNT_ICON_MARGIN = 4;

        public List<ChannelUser> Users;

        /// <summary>
        /// Gets the nickname of the account that a user is logged in to, or null if there is none.
        /// Users with an account have an icon after their name.
        /// </summary>
        public Func<IRCUser, string> FindAccount { get; set; }

        private Texture2D adminGameIcon;
        private Texture2D unknownGameIcon;
        private Texture2D friendIcon;
        private Texture2D ignoreIcon;
        private Texture2D? voiceIcon;
        private Texture2D accountIcon;

        private ToolTip accountToolTip;

        private GameCollection gameCollection;

        public PlayerListBox(WindowManager windowManager, GameCollection gameCollection) : base(windowManager)
        {
            this.gameCollection = gameCollection;

            Users = new List<ChannelUser>();

            var assembly = Assembly.GetAssembly(typeof(GameCollection));
            using Stream cncnetIconStream = assembly.GetManifestResourceStream("DTAClient.Icons.cncneticon.png");
            using Stream unknownIconStream = assembly.GetManifestResourceStream("DTAClient.Icons.unknownicon.png");
            using Stream accountIconStream = assembly.GetManifestResourceStream("DTAClient.Icons.accounticon.png");

            adminGameIcon = AssetLoader.TextureFromImage(Image.Load(cncnetIconStream));
            unknownGameIcon = AssetLoader.TextureFromImage(Image.Load(unknownIconStream));
            friendIcon = AssetLoader.LoadTexture("friendicon.png");
            ignoreIcon = AssetLoader.LoadTexture("ignoreicon.png");

            const string voiceIconName = "voiceicon.png";
            if (AssetLoader.AssetExists(voiceIconName))
                voiceIcon = AssetLoader.LoadTexture(voiceIconName);

            const string accountIconName = "accounticon.png";
            accountIcon = AssetLoader.AssetExists(accountIconName)
                ? AssetLoader.LoadTexture(accountIconName)
                : AssetLoader.TextureFromImage(Image.Load(accountIconStream));
        }

        public override void Initialize()
        {
            base.Initialize();

            accountToolTip = new ToolTip(WindowManager, this);
        }

        public override void Update(GameTime gameTime)
        {
            base.Update(gameTime);

            UpdateAccountToolTip();
        }

        public void AddUser(ChannelUser user)
        {
            XNAListBoxItem item = new XNAListBoxItem();
            UpdateItemInfo(user, item);
            AddItem(item);
        }

        public void UpdateUserInfo(ChannelUser user)
        {
            XNAListBoxItem item = Items.Find(x => x.Tag == user);
            UpdateItemInfo(user, item);
        }

        public override void Draw(GameTime gameTime)
        {
            DrawPanel();

            int height = 2 - (ViewTop % LineHeight);

            for (int i = TopIndex; i < Items.Count; i++)
            {
                XNAListBoxItem lbItem = Items[i];
                var user = (ChannelUser)lbItem.Tag;

                if (height > Height)
                    break;

                int x = TextBorderDistance;

                if (i == SelectedIndex)
                {
                    int drawnWidth;

                    if (DrawSelectionUnderScrollbar || !ScrollBar.IsDrawn() || !EnableScrollbar)
                    {
                        drawnWidth = Width - 2;
                    }
                    else
                    {
                        drawnWidth = Width - 2 - ScrollBar.Width;
                    }

                    FillRectangle(new Rectangle(1, height,
                        drawnWidth, lbItem.TextLines.Count * LineHeight),
                        FocusColor);
                }

                DrawTexture(user.IsAdmin ? adminGameIcon : lbItem.Texture, new Rectangle(x, height,
                        adminGameIcon.Width, adminGameIcon.Height), Color.White);

                x += adminGameIcon.Width + MARGIN;

                // Friend Icon
                if (user.IRCUser.IsFriend)
                {
                    DrawTexture(friendIcon,
                        new Rectangle(x, height,
                        friendIcon.Width, friendIcon.Height), Color.White);

                    x += friendIcon.Width + MARGIN;
                }
                // Ignore Icon
                else if (user.IRCUser.IsIgnored && !user.IsAdmin)
                {
                    DrawTexture(ignoreIcon,
                        new Rectangle(x, height,
                        ignoreIcon.Width, ignoreIcon.Height), Color.White);

                    x += ignoreIcon.Width + MARGIN;
                }

                // Voice Icon
                if (user.HasVoice && voiceIcon != null)
                {
                    DrawTexture(voiceIcon,
                        new Rectangle(x, height, voiceIcon.Width, voiceIcon.Height), Color.White);

                    x += voiceIcon.Width + MARGIN;
                }

                // Player Name
                string name = user.IsAdmin ? user.IRCUser.Name + " " + "(Admin)".L10N("Client:Main:AdminSuffix") : user.IRCUser.Name;
                x += lbItem.TextXPadding;

                if (FindAccount?.Invoke(user.IRCUser) != null)
                    name = DrawAccountIcon(name, x, height);

                DrawStringWithShadow(name, FontIndex,
                    new Vector2(x, height),
                    user.IsAdmin ? Color.Red : lbItem.TextColor);

                height += LineHeight;
            }

            if (DrawBorders)
                DrawPanelBorders();

            DrawChildren(gameTime);
        }

        /// <summary>
        /// Draws the icon of users who are logged in to an account, right after their name.
        /// </summary>
        /// <returns>The name, shortened if there isn't enough room for it and the icon.</returns>
        private string DrawAccountIcon(string name, int x, int y)
        {
            int right = Width - TextBorderDistance - (EnableScrollbar && ScrollBar.IsDrawn() ? ScrollBar.Width : 0);
            int availableWidth = right - x - ACCOUNT_ICON_MARGIN - accountIcon.Width;

            string shownName = name;
            int nameWidth = GetTextWidth(shownName);

            for (int length = name.Length - 1; nameWidth > availableWidth && length > 0; length--)
            {
                shownName = name.Substring(0, length) + "...";
                nameWidth = GetTextWidth(shownName);
            }

            DrawTexture(accountIcon, new Rectangle(x + nameWidth + ACCOUNT_ICON_MARGIN, y + (LineHeight - accountIcon.Height) / 2,
                accountIcon.Width, accountIcon.Height), Color.White);

            return shownName;
        }

        private int GetTextWidth(string text) => (int)Math.Ceiling(Renderer.GetTextDimensions(text, FontIndex).X);

        private void UpdateAccountToolTip()
        {
            string account = IsActive && HoveredIndex >= 0 && HoveredIndex < Items.Count
                ? FindAccount?.Invoke(((ChannelUser)Items[HoveredIndex].Tag).IRCUser)
                : null;

            string text = account == null ? string.Empty : string.Format("CnCNet account: {0}".L10N("Client:Main:PlayerAccountToolTip"), account);

            if (accountToolTip.Text != text)
                accountToolTip.Text = text;

            // Show it beside the list, so that it doesn't cover other names
            if (text != string.Empty)
            {
                accountToolTip.DisplayAtLocation(new Point(GetWindowPoint().X - accountToolTip.Width - MARGIN,
                    Cursor.Location.Y + accountToolTip.Height / 2));
            }
        }

        private void UpdateItemInfo(ChannelUser user, XNAListBoxItem item)
        {
            item.Tag = user;

            if (user.IsAdmin)
            {
                item.Text = user.IRCUser.Name + " " + "(Admin)".L10N("Client:Main:AdminSuffix");
                item.TextColor = Color.Red;
                item.Texture = adminGameIcon;
            }
            else
            {
                item.Text = user.IRCUser.Name;

                if (user.IRCUser.GameID < 0 || user.IRCUser.GameID >= gameCollection.GameList.Count)
                    item.Texture = unknownGameIcon;
                else
                    item.Texture = gameCollection.GameList[user.IRCUser.GameID].Texture;
            }
        }
    }
}