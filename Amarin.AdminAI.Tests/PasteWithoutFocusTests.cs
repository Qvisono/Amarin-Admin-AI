using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Ctrl+V и Shift+Insert вставляют в поле сообщения даже тогда, когда фокус остался в ленте
/// или на кнопке, но не отнимают вставку у других полей и открытых слоёв.
/// </summary>
[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class PasteWithoutFocusTests
{
    private const string InitialText = "черновик: ";
    private const string ClipboardText = "вставка без фокуса";

    private readonly WpfFixture _wpf;

    public PasteWithoutFocusTests(WpfFixture wpf) => _wpf = wpf;

    [Theory]
    [InlineData(Key.V, ModifierKeys.Control)]
    [InlineData(Key.Insert, ModifierKeys.Shift)]
    public void Paste_without_focus_puts_clipboard_text_into_the_composer(Key key, ModifierKeys modifiers)
    {
        var (handled, text, focused) = WithClipboard((window, box) =>
        {
            Keyboard.ClearFocus();
            var result = window.TryPasteFromWindow(modifiers, key);
            return (result, box.Text, ReferenceEquals(Keyboard.FocusedElement, box) || box.IsKeyboardFocused);
        });

        Assert.True(handled);
        Assert.Equal(InitialText + ClipboardText, text);
        Assert.True(focused, "после вставки фокус должен перейти в поле сообщения");
    }

    [Fact]
    public void Paste_keeps_non_paste_shortcuts_and_text_fields_for_themselves()
    {
        var (altGr, plainV, ctrlShiftInsert, inComposer, inSearch, searchFocused, boxText) =
            WithClipboard((window, box) =>
            {
                var altGr = window.TryPasteFromWindow(ModifierKeys.Control | ModifierKeys.Alt, Key.V);
                var plainV = window.TryPasteFromWindow(ModifierKeys.None, Key.V);
                var ctrlShiftInsert = window.TryPasteFromWindow(ModifierKeys.Control | ModifierKeys.Shift, Key.Insert);

                box.Focus();
                var inComposer = window.TryPasteFromWindow(ModifierKeys.Control, Key.V);

                var search = (TextBox)window.FindName("SearchBox")!;
                search.Focus();
                var searchFocused = ReferenceEquals(Keyboard.FocusedElement, search);
                var inSearch = window.TryPasteFromWindow(ModifierKeys.Control, Key.V);

                return (altGr, plainV, ctrlShiftInsert, inComposer, inSearch, searchFocused, box.Text);
            });

        Assert.False(altGr);
        Assert.False(plainV);
        Assert.False(ctrlShiftInsert);
        Assert.False(inComposer);
        Assert.True(searchFocused, "тестовому полю поиска должен передаться фокус");
        Assert.False(inSearch);
        Assert.Equal(InitialText, boxText);
    }

    [Fact]
    public void Paste_does_not_reach_the_composer_under_an_overlay_or_block_shield()
    {
        var (underPalette, underShield) = WithClipboard((window, _) =>
        {
            Keyboard.ClearFocus();
            var paletteHost = (FrameworkElement)window.FindName("PaletteHost")!;
            var previousVisibility = paletteHost.Visibility;
            try
            {
                paletteHost.Visibility = Visibility.Visible;
                var underPalette = window.TryPasteFromWindow(ModifierKeys.Control, Key.V);
                paletteHost.Visibility = previousVisibility;

                window.ChatBlocked = true;
                var underShield = window.TryPasteFromWindow(ModifierKeys.Shift, Key.Insert);
                return (underPalette, underShield);
            }
            finally
            {
                paletteHost.Visibility = previousVisibility;
            }
        });

        Assert.False(underPalette);
        Assert.False(underShield);
    }

    private T WithClipboard<T>(Func<MainWindow, TextBox, T> body) => _wpf.Ui.Invoke(() =>
    {
        var window = Application.Current.Windows.OfType<MainWindow>().Single();
        var box = window.MessageTextBox;
        var previousText = box.Text;
        var previousBlocked = window.ChatBlocked;
        var previousFocus = Keyboard.FocusedElement;
        var previousClipboard = Clipboard.GetDataObject();

        try
        {
            window.ChatBlocked = false;
            box.Text = InitialText;
            Clipboard.SetText(ClipboardText);
            return body(window, box);
        }
        finally
        {
            box.Text = previousText;
            window.ChatBlocked = previousBlocked;
            if (previousClipboard is not null)
            {
                Clipboard.SetDataObject(previousClipboard);
            }
            else
            {
                Clipboard.Clear();
            }

            if (previousFocus is not null)
            {
                Keyboard.Focus(previousFocus);
            }
            else
            {
                Keyboard.ClearFocus();
            }
        }
    });
}
