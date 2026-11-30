#nullable disable
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Brush = System.Windows.Media.Brush;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using UserControl = System.Windows.Controls.UserControl;

namespace ScreenTranslator
{
    public enum HotkeyState
    {
        Idle,           // not being edited
        Recording,      // waiting for the user to press keys
        NeedsModifier,  // the user pressed a bare key; Ctrl, Alt, Shift or Win is required
        Recorded        // a new combination was captured
    }

    /// <summary>
    /// A box the user clicks and then presses the shortcut they want. The owner reads Modifiers and VirtualKey and
    /// shows its own hint text for each HotkeyState.
    /// </summary>
    public partial class HotkeyRecorder : UserControl
    {
        public HotkeyRecorder()
        {
            InitializeComponent();
        }

        public uint Modifiers { get; private set; }
        public uint VirtualKey { get; private set; }

        /// <summary>What "Reset to default" restores.</summary>
        public uint DefaultModifiers { get; set; }
        public uint DefaultVirtualKey { get; set; }

        public event Action<HotkeyState> StateChanged;

        public void SetHotkey(uint modifiers, uint virtualKey)
        {
            Modifiers = modifiers;
            VirtualKey = virtualKey;
            LabelText.Text = AppSettings.FormatHotkey(modifiers, virtualKey);
        }

        private void Box_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            Box.Focus();
            e.Handled = true;
        }

        private void Box_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            Box.BorderBrush = (Brush)FindResource("Accent");
            StateChanged?.Invoke(HotkeyState.Recording);
        }

        private void Box_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            Box.BorderBrush = (Brush)FindResource("LineBrush");
            StateChanged?.Invoke(HotkeyState.Idle);
        }

        private void Box_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            Key key = e.Key;
            if (key == Key.System) key = e.SystemKey;
            else if (key == Key.ImeProcessed) key = e.ImeProcessedKey;
            else if (key == Key.DeadCharProcessed) key = e.DeadCharProcessedKey;

            ModifierKeys modifiers = Keyboard.Modifiers;

            if (key == Key.Tab && modifiers == ModifierKeys.None)
                return; // let keyboard navigation leave the box

            e.Handled = true;

            if (key == Key.Escape && modifiers == ModifierKeys.None)
            {
                Box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                return;
            }

            if (key == Key.None || IsModifierKey(key))
                return; // wait for the actual key

            uint native = ToNativeModifiers(modifiers);
            if (native == 0)
            {
                StateChanged?.Invoke(HotkeyState.NeedsModifier);
                return;
            }

            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            if (vk == 0)
                return;

            SetHotkey(native, vk);
            StateChanged?.Invoke(HotkeyState.Recorded);
        }

        private void Reset_Click(object sender, RoutedEventArgs e)
        {
            SetHotkey(DefaultModifiers, DefaultVirtualKey);
            StateChanged?.Invoke(HotkeyState.Recorded);
        }

        private static bool IsModifierKey(Key key) =>
            key == Key.LeftCtrl || key == Key.RightCtrl ||
            key == Key.LeftAlt || key == Key.RightAlt ||
            key == Key.LeftShift || key == Key.RightShift ||
            key == Key.LWin || key == Key.RWin;

        private static uint ToNativeModifiers(ModifierKeys modifiers)
        {
            uint result = 0;
            if ((modifiers & ModifierKeys.Control) != 0) result |= NativeMethods.ModControl;
            if ((modifiers & ModifierKeys.Alt) != 0) result |= NativeMethods.ModAlt;
            if ((modifiers & ModifierKeys.Shift) != 0) result |= NativeMethods.ModShift;
            if ((modifiers & ModifierKeys.Windows) != 0) result |= NativeMethods.ModWin;
            return result;
        }
    }
}
