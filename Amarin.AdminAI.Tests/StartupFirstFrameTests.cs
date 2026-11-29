using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Amarin.Core;
using Amarin.UI;

namespace Amarin.AdminAI.Tests;

/// <summary>
/// Запуск до первого кадра. <c>Show()</c> выводит окно на экран сразу, а рисует его WPF только
/// после <c>Loaded</c> и раскладки — до 1.30.0 человек всё это время смотрел на белый
/// прямоугольник (под отладчиком — секунды), и дольше всего его держала раскладка длинного списка
/// чатов, которого на первом кадре почти не видно.
/// </summary>
[Collection(WpfCollection.Name)]
[Trait(WpfCollection.Category, WpfCollection.Trait)]
public sealed class StartupFirstFrameTests : IDisposable
{
    private const int WmEraseBkgnd = 0x0014;
    private const uint ClrInvalid = 0xFFFFFFFF;

    private readonly WpfFixture _wpf;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "amarin-first-frame-" + Guid.NewGuid().ToString("N"));

    public StartupFirstFrameTests(WpfFixture wpf) => _wpf = wpf;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("--tray", WindowState.Normal)]
    [InlineData("--wake", WindowState.Maximized)]
    public Task Tray_start_keeps_the_native_window_hidden_and_preserves_its_state(string argument, WindowState savedState) =>
        _wpf.Ui.Invoke(async () =>
        {
            const string draftText = "Незаконченный черновик";
            using var services = UiServices.Build(_root, "", new HttpClientHandler());
            services.Settings.AutoCheckUpdates = false;
            services.Drafts.Save(DraftStore.NewChatKey, new ChatDraftContent(draftText, [], [], []));
            var window = new MainWindow
            {
                Left = -32000,
                Top = 0,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            try
            {
                window.AttachServices(services);
                var handle = new WindowInteropHelper(window).EnsureHandle();
                Assert.NotEqual(IntPtr.Zero, handle);
                window.WindowState = savedState;
                var becameVisible = false;
                window.IsVisibleChanged += (_, args) => becameVisible |= args.NewValue is true;

                var action = StartupArgs.Parse([argument]).Action;
                Assert.True(window.PrepareStartup(action, trayIconShown: true));
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                Assert.True(window.IsHiddenToTray);
                Assert.False(becameVisible);
                Assert.False(IsWindowVisible(handle));
                Assert.Equal(savedState, window.WindowState);
                Assert.True(window.ShowInTaskbar);
                Assert.True(window.ShowActivated);

                var input = Assert.IsType<TextBox>(window.FindName("MessageTextBox"));
                Assert.Equal(draftText, input.Text);

                if (savedState == WindowState.Normal)
                {
                    // Повторная инициализация при Loaded подхватила бы уже другую копию черновика.
                    services.Drafts.Note(DraftStore.NewChatKey, new ChatDraftContent("Другой черновик", [], [], []));
                    window.ShowActivated = false;
                    window.ShowInTaskbar = false;
                    window.Show();
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                    Assert.True(window.IsLoaded);
                    Assert.Equal(draftText, input.Text);
                }
            }
            finally
            {
                window.Close();
            }
        });

    [Theory]
    [InlineData("--tray", WindowState.Normal)]
    [InlineData("--wake", WindowState.Minimized)]
    public void Without_a_tray_icon_the_window_remains_accessible(string argument, WindowState expectedState) =>
        _wpf.Ui.Invoke<object?>(() =>
        {
            var window = new MainWindow();
            try
            {
                var action = StartupArgs.Parse([argument]).Action;
                Assert.False(window.PrepareStartup(action, trayIconShown: false));
                Assert.False(window.IsHiddenToTray);
                Assert.Equal(expectedState, window.WindowState);
                Assert.True(window.ShowInTaskbar);
                Assert.Equal(expectedState != WindowState.Minimized, window.ShowActivated);
                return null;
            }
            finally
            {
                window.Close();
            }
        });

    /// <summary>
    /// До первого кадра окно стирает фон цветом фона темы, а после — не трогает: иначе заливка
    /// закрашивала бы уже нарисованное.
    /// </summary>
    [Fact]
    public async Task Until_the_first_frame_the_window_erases_to_the_theme_background()
    {
        var (theme, before, after) = await _wpf.Ui.Invoke(async () =>
        {
            var window = new MainWindow
            {
                Left = -32000,
                Top = 0,
                Width = 900,
                Height = 600,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            try
            {
                var handle = new WindowInteropHelper(window).EnsureHandle();
                var expected = ((SolidColorBrush)window.FindResource("Bg.Window")).Color;
                var early = EraseInto(handle);

                var rendered = new TaskCompletionSource();
                window.ContentRendered += (_, _) => rendered.TrySetResult();
                window.Show();
                await rendered.Task;
                return (ColorRef(expected), early, EraseInto(handle));
            }
            finally
            {
                window.Close();
            }
        });

        Assert.Equal(theme.ToString("X6", CultureInfo.InvariantCulture), before.ToString("X6", CultureInfo.InvariantCulture));
        Assert.Equal("FFFFFF", after.ToString("X6", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// То, что видит человек: окно показано, поток окна занят (как обработчиками <c>Loaded</c> на
    /// запуске), кадра ещё нет — а на экране на месте окна фон темы, не белое. Читается сам экран.
    /// </summary>
    /// <remarks>
    /// Окно стоит поверх всех две секунды. При погашенном мониторе DWM составляет кадр раз в
    /// секунду, поэтому сверяются только последние 400 мс: их кадр составлен не раньше 600 мс после
    /// показа, когда анимация появления окна уже закончилась. Заблокированный экран не читается
    /// вовсе (GetPixel отдаёт CLR_INVALID) — тогда проверять нечего.
    /// </remarks>
    [Fact]
    public async Task A_busy_window_before_its_first_frame_shows_the_theme_background_not_white()
    {
        const int BusyMs = 2000;
        var (theme, samples) = await _wpf.Ui.Invoke(async () =>
        {
            var window = new MainWindow
            {
                Left = 120,
                Top = 120,
                Width = 700,
                Height = 500,
                Topmost = true,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            try
            {
                var handle = new WindowInteropHelper(window).EnsureHandle();
                _ = GetWindowRect(handle, out var bounds);
                var x = (bounds.Left + bounds.Right) / 2;
                var y = (bounds.Top + bounds.Bottom) / 2;
                var color = ((SolidColorBrush)window.FindResource("Bg.Window")).Color;

                var watch = Stopwatch.StartNew();
                var busyEnd = 0L;
                window.Loaded += (_, _) =>
                {
                    Thread.Sleep(BusyMs);
                    Interlocked.Exchange(ref busyEnd, watch.ElapsedMilliseconds);
                };

                var taken = new List<(long At, uint Pixel)>();
                using var stop = new CancellationTokenSource();
                var sampler = Task.Run(() =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        var screen = GetDC(IntPtr.Zero);
                        var pixel = GetPixel(screen, x, y);
                        _ = ReleaseDC(IntPtr.Zero, screen);
                        lock (taken)
                        {
                            taken.Add((watch.ElapsedMilliseconds, pixel));
                        }

                        Thread.Sleep(40);
                    }
                });

                var rendered = new TaskCompletionSource();
                window.ContentRendered += (_, _) => rendered.TrySetResult();
                window.Show();
                await rendered.Task;
                await stop.CancelAsync();
                await sampler;

                var end = Interlocked.Read(ref busyEnd);
                List<uint> late;
                lock (taken)
                {
                    late = taken.Where(sample => sample.At >= end - 400 && sample.At < end).Select(sample => sample.Pixel).ToList();
                }

                return (ColorRef(color), late);
            }
            finally
            {
                window.Close();
            }
        });

        // Экран заперт или фон темы сам белый (контрастная тема) — отличить нечего.
        if (samples.Count == 0 || samples.All(pixel => pixel == ClrInvalid) || theme == 0xFFFFFF)
        {
            return;
        }

        Assert.All(samples, pixel => Assert.True(
            Close(pixel, theme),
            $"на месте окна 0x{pixel:X6}, а фон темы 0x{theme:X6}"));
    }

    /// <summary>
    /// К первому кадру построены только строки, которые видны в колонке, — их хватает, чтобы
    /// заполнить её доверху; остальные дописываются сразу за кадром, а построенные остаются теми же
    /// объектами.
    /// </summary>
    [Fact]
    public async Task The_first_frame_lays_out_only_the_chats_in_view_and_the_rest_follow()
    {
        var outcome = await _wpf.Ui.Invoke(async () =>
        {
            var services = UiServices.Build(_root, "k", new HttpClientHandler());
            services.Settings.AutoCheckUpdates = false;
            for (var i = 0; i < 300; i++)
            {
                services.ChatStore.Save(new ChatSession
                {
                    Id = "c" + i.ToString("000", CultureInfo.InvariantCulture),
                    Title = "Чат " + i.ToString(CultureInfo.InvariantCulture),
                    CreatedAt = DateTime.Now.AddHours(-i),
                    UpdatedAt = DateTime.Now.AddHours(-i)
                });
            }

            services.ChatStore.Flush();
            var window = new MainWindow
            {
                Left = -32000,
                Top = 0,
                Width = 1100,
                Height = 700,
                ShowActivated = false,
                ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.Manual
            };
            try
            {
                window.AttachServices(services);
                var panel = (Panel)window.FindName("ChatListPanel")!;
                var scroller = (ScrollViewer)window.FindName("SideBarScrollViewer")!;

                // Show() возвращается после первого кадра: Loaded и отрисовка идут внутри него.
                window.Show();
                var first = panel.Children.Cast<UIElement>().ToList();
                var filled = scroller.ExtentHeight >= scroller.ViewportHeight;

                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                var all = panel.Children.Cast<UIElement>().ToList();
                var kept = first.Select((element, i) => i < all.Count && ReferenceEquals(all[i], element)).All(same => same);
                var chats = all.OfType<Button>().Count(button => button.Tag is string);
                return (First: first.Count, filled, kept, chats);
            }
            finally
            {
                window.Close();
            }
        });

        Assert.InRange(outcome.First, 1, 60);
        Assert.True(outcome.filled, "первый экран короче колонки");
        Assert.True(outcome.kept, "строки первого экрана построены заново");
        Assert.Equal(300, outcome.chats);
    }

    private static bool Close(uint pixel, uint expected)
    {
        for (var shift = 0; shift < 24; shift += 8)
        {
            if (Math.Abs((int)((pixel >> shift) & 0xFF) - (int)((expected >> shift) & 0xFF)) > 3)
            {
                return false;
            }
        }

        return true;
    }

    private static uint ColorRef(Color color) => (uint)(color.R | (color.G << 8) | (color.B << 16));

    /// <summary>
    /// Шлёт окну <c>WM_ERASEBKGND</c> с битмапом в памяти, заранее залитым белым, и читает его.
    /// </summary>
    private static uint EraseInto(IntPtr window)
    {
        var screen = GetDC(IntPtr.Zero);
        var dc = CreateCompatibleDC(screen);
        var bitmap = CreateCompatibleBitmap(screen, 8, 8);
        _ = ReleaseDC(IntPtr.Zero, screen);
        var previous = SelectObject(dc, bitmap);
        try
        {
            var all = new Rect { Left = 0, Top = 0, Right = 8, Bottom = 8 };
            _ = FillRect(dc, ref all, GetStockObject(0));
            _ = SendMessage(window, WmEraseBkgnd, dc, IntPtr.Zero);
            return GetPixel(dc, 4, 4);
        }
        finally
        {
            _ = SelectObject(dc, previous);
            _ = DeleteObject(bitmap);
            _ = DeleteDC(dc);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hdc, ref Rect rect, IntPtr brush);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr handle);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int index);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr hdc, int x, int y);
}
