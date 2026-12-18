using System.Globalization;
using System.Runtime.Versioning;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Amarin.Core;
using Image = System.Windows.Controls.Image;

namespace Amarin.UI
{
    [SupportedOSPlatform("windows")]
    public partial class MainWindow
    {
        private const string AvatarFileName = "avatar.png";

        // Оставляем запас разрешения для показа аватара крупнее значка в боковой панели.
        private const int AvatarPixels = 512;

        private Action<string>? _nameDialogCommit;
        private Func<string, string?>? _nameDialogValidate;
        private Action? _nameDialogDelete;

        private ProfileStore ProfileStore => _services!.Profiles;

        private UserProfile ActiveProfile => ProfileStore.Active(_services!.ProfileRegistry);

        private void LoadAccountUi()
        {
            if (_services is null)
            {
                return;
            }

            var profile = ActiveProfile;
            var isDefault = ProfileStore.IsDefault(profile.Id);
            SidebarAccountName.Text = profile.Name;
            SidebarAccountMode.Text = Loc.Get(
                isDefault ? "S.Account.LocalMode" : "S.Account.ExtraProfileShort");
            ApplyAvatar(profile);

            if (BuiltPage<SettingsProfilePage>() is not { } page)
            {
                return;
            }

            page.AccountNameText.Text = profile.Name;
            page.AccountNameHint.Text = profile.Name;
            page.AccountModeText.Text = Loc.Get(isDefault ? "S.Account.ModeMain" : "S.Account.ModeExtra");
            page.AccountPasswordHint.Text = Loc.Get(
                profile.HasPassword ? "S.Account.PasswordSet" : "S.Account.PasswordNotSet");
            page.RemovePasswordButton.IsEnabled = profile.HasPassword;
            page.ChangePasswordButton.Content = Loc.Get(
                profile.HasPassword ? "S.Common.Change" : "S.Account.SetPassword");
            page.LockOnStartupToggle.IsChecked = profile.LockOnStartup;
            page.LockOnStartupToggle.IsEnabled = profile.HasPassword;
            LoadAutoLock(page, profile.HasPassword);
        }

        // Иначе окно начнёт перетаскивание и перехватит отпускание кнопки мыши.
        private void AccountArea_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) => e.Handled = true;

        private void AccountArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            OpenSettings(SettingsUi.NavProfile);
        }

        // Без пароля профиль нельзя разблокировать. Выбор сохраняем на случай повторной установки пароля.
        private void LoadAutoLock(SettingsProfilePage page, bool hasPassword)
        {
            var wasLoading = _settingsUiLoading;
            _settingsUiLoading = true;
            try
            {
                var minutes = AutoLock.Normalize(_services!.Settings.AutoLockMinutes);
                foreach (var item in page.AutoLockCombo.Items.OfType<ComboBoxItem>())
                {
                    var value = int.Parse((string)item.Tag, CultureInfo.InvariantCulture);
                    if (value > 0)
                    {
                        item.Content = Loc.Format("S.Security.Minutes", value);
                    }

                    if (value == minutes)
                    {
                        page.AutoLockCombo.SelectedItem = item;
                    }
                }
            }
            finally
            {
                _settingsUiLoading = wasLoading;
            }

            page.AutoLockCombo.IsEnabled = hasPassword;
            page.LockNowButton.IsEnabled = hasPassword;
            page.AutoLockDesc.SetResourceReference(TextBlock.TextProperty,
                hasPassword ? "S.Security.AutoLockDesc" : "S.Security.AutoLockNeedsPassword");
            page.AutoLockDesc.SetResourceReference(TextBlock.ForegroundProperty, hasPassword ? "Text.Dim" : "Status.Warning");
        }

        private void AutoLockCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_settingsUiLoading || _services is null || ProfilePage.AutoLockCombo.SelectedItem is not ComboBoxItem { Tag: string tag })
            {
                return;
            }

            _services.Settings.AutoLockMinutes = int.Parse(tag, CultureInfo.InvariantCulture);
            _services.SettingsStore.Save(_services.Settings);
        }

        private void LockNowButton_Click(object sender, RoutedEventArgs e) => LockNow();

        private void ApplyAvatar(UserProfile profile)
        {
            var path = AvatarPath(profile);
            var source = path is not null && File.Exists(path) ? LoadAvatar(path) : null;

            if (BuiltPage<SettingsProfilePage>() is { } page)
            {
                page.AccountAvatarImage.Source = source;
                page.AccountAvatarImage.Visibility = source is null ? Visibility.Collapsed : Visibility.Visible;
                page.AccountAvatarLetter.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
                page.AccountAvatarLetter.Text = FirstLetter(profile.Name);
                page.RemoveAvatarButton.IsEnabled = source is not null;
            }

            ApplySidebarAvatar(profile, source);
        }

        private void ApplySidebarAvatar(UserProfile profile, BitmapImage? source)
        {
            if (SidebarAvatarImage is null || SidebarAvatarLetter is null)
            {
                return;
            }

            SidebarAvatarImage.Source = source;
            SidebarAvatarImage.Visibility = source is null ? Visibility.Collapsed : Visibility.Visible;
            SidebarAvatarLetter.Visibility = source is null ? Visibility.Visible : Visibility.Collapsed;
            SidebarAvatarLetter.Text = FirstLetter(profile.Name);
        }

        private string? AvatarPath(UserProfile profile) =>
            string.IsNullOrWhiteSpace(profile.AvatarFileName)
                ? null
                : Path.Combine(ProfileStore.DataRootFor(profile.Id), profile.AvatarFileName);

        private static string FirstLetter(string? name) =>
            string.IsNullOrWhiteSpace(name) ? "?" : name.Trim()[..1].ToUpperInvariant();

        // Файл заменяется по тому же пути, поэтому одного URI недостаточно для проверки кэша.
        private static (string Path, DateTime Written, long Length, BitmapImage Image)? _avatar;

        private static BitmapImage? LoadAvatar(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (_avatar is { } cached &&
                    string.Equals(cached.Path, path, StringComparison.OrdinalIgnoreCase) &&
                    cached.Written == info.LastWriteTimeUtc &&
                    cached.Length == info.Length)
                {
                    return cached.Image;
                }

                var image = LoadFrozen(path, AvatarDecodeWidth);
                if (image is not null)
                {
                    _avatar = (path, info.LastWriteTimeUtc, info.Length, image);
                }

                return image;
            }
            catch (Exception ex) when (ex is IOException or NotSupportedException or ArgumentException)
            {
                return null;
            }
        }

        private const int AvatarDecodeWidth = 144;

        // OnLoad освобождает файл для перезаписи, IgnoreImageCache исключает старую картинку по тому же URI.
        private static BitmapImage? LoadFrozen(string path, int decodePixelWidth)
        {
            try
            {
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                image.UriSource = new Uri(path);
                if (decodePixelWidth > 0)
                {
                    image.DecodePixelWidth = decodePixelWidth;
                }

                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex)
                when (ex is IOException or NotSupportedException or ArgumentException or UriFormatException)
            {
                return null;
            }
        }

        private void ChangeAvatarButton_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = Loc.Get("S.Account.Avatar"),
                // Кодек WebP есть не на всех системах. Маски файлов нельзя отдавать на перевод.
                Filter = Loc.Get("S.Account.Images") + "|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff|" +
                         Loc.Get("S.Common.AllFiles") + "|*.*"
            };

            if (dialog.ShowDialog(this) != true)
            {
                return;
            }

            var profile = ActiveProfile;
            var target = Path.Combine(ProfileStore.DataRootFor(profile.Id), AvatarFileName);
            try
            {
                var original = LoadForCrop(dialog.FileName);
                if (original is null)
                {
                    Inform(Loc.Get("S.Account.ImageFailedTitle"), Loc.Get("S.Account.ImageUnreadable"));
                    return;
                }

                if (AvatarCropWindow.Choose(original, this) is not { } selection)
                {
                    return;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);

                using (var stream = File.Create(target))
                {
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(SquareAvatar(original, selection)));
                    encoder.Save(stream);
                }

                profile.AvatarFileName = AvatarFileName;
                SaveProfiles();
                ApplyAvatar(profile);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                Inform(Loc.Get("S.Account.ImageFailedTitle"), ex.Message);
            }
        }

        // Обрезка и предпросмотр должны одинаково учитывать ориентацию EXIF.
        private static BitmapSource? LoadForCrop(string path) => LoadFrozen(path, decodePixelWidth: 0);

        private static BitmapSource SquareAvatar(BitmapSource source, Int32Rect selection)
        {
            var cropped = new CroppedBitmap(source, selection);
            var scale = AvatarPixels / (double)selection.Width;
            var scaled = new TransformedBitmap(cropped, new ScaleTransform(scale, scale));
            scaled.Freeze();
            return scaled;
        }

        private void RemoveAvatarButton_Click(object sender, RoutedEventArgs e)
        {
            var profile = ActiveProfile;
            var path = AvatarPath(profile);
            profile.AvatarFileName = null;
            SaveProfiles();
            ApplyAvatar(profile);

            try
            {
                if (path is not null && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Удаление файла можно пропустить после отвязки аватара от профиля.
            }
        }

        private void ChangeNameButton_Click(object sender, RoutedEventArgs e)
        {
            var profile = ActiveProfile;
            OpenNameDialog(
                Loc.Get("S.Account.UserName"),
                profile.Name,
                name =>
                {
                    profile.Name = name;
                    SaveProfiles();
                    LoadAccountUi();
                });
        }

        // При своей проверке пустой ввод допустим, например для снятия лимита токенов.
        private void OpenNameDialog(
            string title,
            string current,
            Action<string> commit,
            string? action = null,
            string? placeholder = null,
            string? hint = null,
            Func<string, string?>? validate = null)
        {
            _nameDialogCommit = commit;
            _nameDialogValidate = validate;
            NameDialogTitle.Text = title;
            NameInput.Text = current;
            NameInput.Tag = placeholder;
            NameDialogHint.Text = hint ?? "";
            NameDialogHint.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
            NameSaveButton.Content = action ?? Loc.Get("S.Common.Save");
            NameError.Text = "";

            // Для тега OpenTagDialog включает эти элементы после общего сброса.
            NameColorRow.Visibility = Visibility.Collapsed;
            NameDeleteButton.Visibility = Visibility.Collapsed;
            _nameDialogDelete = null;
            NameOverlay.Visibility = Visibility.Visible;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                NameInput.Focus();
                NameInput.SelectAll();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        private void NameCancelButton_Click(object sender, RoutedEventArgs e)
        {
            NameOverlay.Visibility = Visibility.Collapsed;
            _nameDialogCommit = null;
            _nameDialogValidate = null;
            _nameDialogDelete = null;
        }

        private void NameDeleteButton_Click(object sender, RoutedEventArgs e)
        {
            var delete = _nameDialogDelete;
            NameCancelButton_Click(sender, e);
            delete?.Invoke();
        }

        private void NameSaveButton_Click(object sender, RoutedEventArgs e)
        {
            var name = NameInput.Text.Trim();
            var error = _nameDialogValidate is { } validate
                ? validate(name)
                : name.Length == 0 ? Loc.Get("S.Account.NameEmpty") : null;
            if (error is not null)
            {
                NameError.Text = error;
                return;
            }

            var commit = _nameDialogCommit;
            NameOverlay.Visibility = Visibility.Collapsed;
            _nameDialogCommit = null;
            _nameDialogValidate = null;
            commit?.Invoke(name);
        }

        private void NameInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                NameSaveButton_Click(sender, e);
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                NameCancelButton_Click(sender, e);
            }
        }

        private void ChangePasswordButton_Click(object sender, RoutedEventArgs e)
        {
            var profile = ActiveProfile;

            if (profile.HasPassword && !PasswordWindow.Confirm(profile, this))
            {
                return;
            }

            var password = PasswordWindow.SetNew(this);
            if (password is null)
            {
                return;
            }

            var (hash, salt) = PasswordHash.Create(password);
            profile.PasswordHash = hash;
            profile.PasswordSalt = salt;
            SaveProfiles();
            LoadAccountUi();
            Inform(Loc.Get("S.Account.PasswordSavedTitle"), Loc.Get("S.Account.PasswordSaved"), NoticeTone.Info);
        }

        private void RemovePasswordButton_Click(object sender, RoutedEventArgs e)
        {
            var profile = ActiveProfile;
            if (!profile.HasPassword || !PasswordWindow.Confirm(profile, this))
            {
                return;
            }

            profile.PasswordHash = null;
            profile.PasswordSalt = null;
            profile.LockOnStartup = false;
            SaveProfiles();
            LoadAccountUi();
        }

        private void LockOnStartupToggle_Changed(object sender, RoutedEventArgs e)
        {
            if (_settingsUiLoading || _services is null)
            {
                return;
            }

            var profile = ActiveProfile;
            var wanted = ProfilePage.LockOnStartupToggle.IsChecked == true;
            if (wanted && !profile.HasPassword)
            {
                ProfilePage.LockOnStartupToggle.IsChecked = false;
                Inform(Loc.Get("S.Account.SetPasswordFirstTitle"), Loc.Get("S.Account.SetPasswordFirst"));
                return;
            }

            profile.LockOnStartup = wanted;
            SaveProfiles();
        }

        private void SwitchAccountButton_Click(object sender, RoutedEventArgs e)
        {
            RefreshProfileList();
            ProfileLockNowButton.Visibility = ActiveProfileHasPassword ? Visibility.Visible : Visibility.Collapsed;
            ProfileOverlay.Visibility = Visibility.Visible;
        }

        private void ProfileLockNowButton_Click(object sender, RoutedEventArgs e)
        {
            ProfileOverlay.Visibility = Visibility.Collapsed;
            LockNow();
        }

        private void ProfileCloseButton_Click(object sender, RoutedEventArgs e) =>
            ProfileOverlay.Visibility = Visibility.Collapsed;

        private void CreateProfileButton_Click(object sender, RoutedEventArgs e)
        {
            ProfileOverlay.Visibility = Visibility.Collapsed;
            OpenNameDialog(
                Loc.Get("S.Account.NewProfile"),
                "",
                name =>
                {
                    var created = ProfileStore.Create(_services!.ProfileRegistry, name);
                    SwitchToProfile(created.Id);
                },
                Loc.Get("S.Common.Create"),
                Loc.Get("S.Account.ProfileNamePlaceholder"));
        }

        private void RefreshProfileList()
        {
            ProfileList.Children.Clear();
            var registry = _services!.ProfileRegistry;
            foreach (var profile in registry.Profiles)
            {
                ProfileList.Children.Add(CreateProfileRow(profile, profile.Id == registry.ActiveProfileId));
            }
        }

        private FrameworkElement CreateProfileRow(UserProfile profile, bool active)
        {
            var grid = new Grid { Margin = new Thickness(8, 6, 8, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var chip = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 10, 0)
            };
            chip.SetResourceReference(Border.BackgroundProperty, "Bg.Selected");
            RoundedClip.SetRadius(chip, 6);

            var path = AvatarPath(profile);
            if (path is not null && File.Exists(path) && LoadAvatar(path) is { } source)
            {
                chip.Child = new Image { Source = source, Stretch = Stretch.UniformToFill };
            }
            else
            {
                var letter = new TextBlock
                {
                    Text = FirstLetter(profile.Name),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                letter.SetResourceReference(TextBlock.ForegroundProperty, "Text.Secondary");
                chip.Child = letter;
            }

            grid.Children.Add(chip);

            var labels = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { Text = profile.Name, FontSize = 12.5 };
            name.SetResourceReference(TextBlock.ForegroundProperty, "Text.Body");
            labels.Children.Add(name);

            var notes = new List<string>();
            if (active)
            {
                notes.Add(Loc.Get("S.Account.ProfileCurrent"));
            }

            if (profile.HasPassword)
            {
                notes.Add(Loc.Get("S.Account.ProfileHasPassword"));
            }

            if (ProfileStore.IsDefault(profile.Id))
            {
                notes.Add(Loc.Get("S.Account.ProfileMain"));
            }

            if (notes.Count > 0)
            {
                var hint = new TextBlock { Text = string.Join(" · ", notes), FontSize = 10.5 };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "Text.Faint");
                labels.Children.Add(hint);
            }

            Grid.SetColumn(labels, 1);
            grid.Children.Add(labels);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            if (!active)
            {
                var open = new Button
                {
                    Content = Loc.Get("S.Common.Open"),
                    Style = (Style)FindResource("DialogSecondaryButton"),
                    Margin = new Thickness(0, 0, 6, 0)
                };
                open.Click += (_, _) => SwitchToProfile(profile.Id);
                buttons.Children.Add(open);
            }

            // Папка основного профиля содержит и остальные профили.
            if (!ProfileStore.IsDefault(profile.Id))
            {
                var delete = new Button
                {
                    Content = Loc.Get("S.Common.Delete"),
                    Style = (Style)FindResource("DialogSecondaryButton")
                };
                delete.Click += (_, _) => DeleteProfile(profile);
                buttons.Children.Add(delete);
            }

            Grid.SetColumn(buttons, 2);
            grid.Children.Add(buttons);
            return grid;
        }

        private void DeleteProfile(UserProfile profile) => Detached.Run(DeleteProfileAsync(profile), "delete_profile");

        private async Task DeleteProfileAsync(UserProfile profile)
        {
            var confirmed = await ShowNoticeAsync(
                Loc.Format("S.Account.DeleteProfileTitle", profile.Name),
                Loc.Get("S.Account.DeleteProfileConfirm"),
                Loc.Get("S.Common.Delete"),
                Loc.Get("S.Common.Cancel"),
                NoticeTone.Danger);
            if (!confirmed || _services is null)
            {
                return;
            }

            // Удаление сразу меняет активный id и обошло бы проверку занятости и сохранение чатов.
            if (profile.Id == _services.ProfileRegistry.ActiveProfileId)
            {
                SwitchToProfile(ProfileStore.DefaultProfileId);
                if (profile.Id == _services.ProfileRegistry.ActiveProfileId)
                {
                    return;
                }
            }

            ProfileStore.Delete(_services.ProfileRegistry, profile.Id);
            RefreshProfileList();
        }

        private void SwitchToProfile(string profileId)
        {
            // Фоновый ход иначе сохранит чат в папке нового профиля.
            if (_services is null || AnyTurnRunning)
            {
                return;
            }

            var registry = _services.ProfileRegistry;
            var target = registry.Profiles.FirstOrDefault(p => p.Id == profileId);
            if (target is null || target.Id == registry.ActiveProfileId)
            {
                ProfileOverlay.Visibility = Visibility.Collapsed;
                return;
            }

            if (target.IsLocked && !PasswordWindow.Unlock(target, this))
            {
                return;
            }

            if (!TryPauseSchedule(out var pause))
            {
                Inform(Loc.Get("S.Schedule.Tab"), Loc.Get("S.Schedule.Busy"));
                return;
            }

            using var schedulePause = pause;
            PersistCurrent();
            FlushPendingPersists();
            StashDraft();
            FlushDraft();
            if (!_services.ChatStore.TryFlush() || !_services.Ledger.TryFlush())
            {
                Inform(Loc.Get("S.SavedFile.SaveFailedTitle"), Loc.Get("S.Profile.FlushFailed"));
                return;
            }

            registry.ActiveProfileId = target.Id;
            ProfileStore.Save(registry);
            _services.UseProfile(ProfileStore.DataRootFor(target.Id));
            PushKeysToPickers();
            OnDeferredProfileChanged();
            ApplyFoxForProfile();
            StartTextIndexBuild();

            ProfileOverlay.Visibility = Visibility.Collapsed;
            ClearPendingAttachments();

            ClearStatusNote();
            StartNewSession(persist: false);

            DiscardTemporaryChats();
            ResetChatListView();
            SetSidebarCollapsed(_services.Settings.SidebarCollapsed);
            RestoreDraft(_session);
            RefreshChatList();
            LoadSettingsUi();
            ApplyProfileWideSettings();
            BuiltPage<SettingsInstructionsPage>()?.ResetForProfile();
        }

        // LoadSettingsUi обновляет оформление, но системные настройки остаются от прежнего профиля.
        private void ApplyProfileWideSettings()
        {
            if (_services is null)
            {
                return;
            }

            LanguageManager.Apply(_services.Settings.LanguageCode);
            ApplyAccessibility();
            ApplyWindowsIntegration();
        }

        private void SaveProfiles() => ProfileStore.Save(_services!.ProfileRegistry);
    }
}
