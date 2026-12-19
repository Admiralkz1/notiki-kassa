using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using Notikikassa.Core;
using Notikikassa.Data;
using Notikikassa.Desktop.Services;
using Notikikassa.Core.Backup;
using Notikikassa.Core.Domain;
using Notikikassa.Core.Security;
using Notikikassa.Core.Services;

namespace Notikikassa.Desktop.ViewModels
{
    public class BackupRow
    {
        public BackupFile File { get; set; }
        public string Date => File.CreatedUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
        public string Kind => BackupNaming.KindTitle(File.Kind);
        public string Size => (File.SizeBytes / 1024.0 / 1024.0).ToString("0.0") + " МБ";
    }

    public class BackupViewModel : ViewModelBase
    {
        private readonly AppServices _ctx; private readonly User _user;
        private string _folder, _maxMb, _message, _error; private BackupRow _selected;

        public ObservableCollection<BackupRow> Backups { get; } = new ObservableCollection<BackupRow>();
        public string ExternalFolder { get => _folder; set => Set(ref _folder, value); }
        public string MaxImageMb { get => _maxMb; set => Set(ref _maxMb, value); }
        public string Message { get => _message; set => Set(ref _message, value); }
        public string Error { get => _error; set => Set(ref _error, value); }
        public BackupRow Selected { get => _selected; set => Set(ref _selected, value); }
        // Касса и филиал: основа для будущего объединения данных нескольких касс.
        private string _branchName, _terminalCode;
        public string BranchName { get => _branchName; set => Set(ref _branchName, value); }
        public string TerminalCode { get => _terminalCode; set => Set(ref _terminalCode, value); }
        public string DatabaseIdText { get; private set; }
        public RelayCommand SaveIdentityCommand { get; }

        public string LastBackupText { get; private set; }
        public string WarningText { get; private set; }
        public Visibility WarningVisibility => string.IsNullOrEmpty(WarningText) ? Visibility.Collapsed : Visibility.Visible;
        public string LocalFolderText => "Папка на этом компьютере: " + _ctx.Paths.Backups;

        public RelayCommand CreateCommand { get; }
        public RelayCommand PickFolderCommand { get; }
        public RelayCommand SaveSettingsCommand { get; }
        public RelayCommand RestoreSelectedCommand { get; }
        public RelayCommand RestoreFileCommand { get; }

        public BackupViewModel(AppServices ctx, User user)
        {
            _ctx = ctx; _user = user;
            Permissions.Require(user, Permission.ManageBackups);
            CreateCommand = new RelayCommand(CreateNow);
            PickFolderCommand = new RelayCommand(PickFolder);
            SaveSettingsCommand = new RelayCommand(SaveSettings);
            SaveIdentityCommand = new RelayCommand(SaveIdentity);
            RestoreSelectedCommand = new RelayCommand(() => { if (_selected != null) Restore(System.IO.Path.Combine(_ctx.Paths.Backups, _selected.File.FileName)); else Error = "Выберите копию в списке."; });
            RestoreFileCommand = new RelayCommand(() =>
            {
                var dlg = new OpenFileDialog { Title = "Выберите файл резервной копии", Filter = "Резервные копии (*.zip)|*.zip", InitialDirectory = _ctx.Paths.Backups };
                if (dlg.ShowDialog() == true) Restore(dlg.FileName);
            });
            AppSettings s;
            try { s = _ctx.Settings.Load(); }
            catch (Exception ex) { Error = "Настройки недоступны: " + ex.Message; return; }
            ExternalFolder = s.BackupFolder ?? ""; MaxImageMb = s.MaxImageMb.ToString();
            BranchName = _ctx.Meta.BranchName; TerminalCode = _ctx.Meta.TerminalCode; DatabaseIdText = "Идентификатор базы: " + _ctx.Meta.DatabaseId;
            Refresh();
        }

        private void Refresh()
        {
            AppSettings s;
            try { s = _ctx.Settings.Load(); }
            catch (Exception ex) { Error = "Настройки недоступны: " + ex.Message; return; }
            LastBackupText = s.LastBackupUtc.HasValue ? "Последняя успешная копия: " + s.LastBackupUtc.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "Успешных копий ещё не было.";
            var parts = new[] { BackupStatus.Warning(s.LastBackupUtc, DateTime.UtcNow), _ctx.BackupState.LastError }.Where(x => !string.IsNullOrEmpty(x));
            WarningText = string.Join("\n", parts);
            Backups.Clear(); foreach (var f in _ctx.Backup.List()) Backups.Add(new BackupRow { File = f });
            foreach (var p in new[] { "LastBackupText", "WarningText", "WarningVisibility" }) Raise(p);
            _ctx.BackupState.Notify();
        }

        private void PickFolder()
        {
            var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "Папка для резервных копий (флешка или внешний диск)", ShowNewFolderButton = true };
            if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK) ExternalFolder = dlg.SelectedPath;
        }

        private void SaveSettings()
        {
            Error = null; Message = null;
            if (!int.TryParse(MaxImageMb, out var mb) || mb < 1 || mb > 100) { Error = "Максимальный размер фото — число от 1 до 100 МБ."; return; }
            try
            {
                var saved = _ctx.Settings.Update(current =>
                {
                    current.BackupFolder = string.IsNullOrWhiteSpace(ExternalFolder) ? null : ExternalFolder.Trim();
                    current.MaxImageMb = mb;
                });
                _ctx.Images.MaxBytes = saved.MaxImageBytes;
            }
            catch (System.Exception ex) { Error = "Не удалось сохранить настройки: " + ex.Message; return; }
            Message = "Настройки сохранены.";
            Refresh();
        }

        private void SaveIdentity()
        {
            Error = null; Message = null;
            try
            {
                _ctx.Meta.SaveIdentity(BranchName, TerminalCode);
                TerminalCode = _ctx.Meta.TerminalCode; // показываем нормализованный код (верхний регистр)
                Message = string.IsNullOrEmpty(TerminalCode)
                    ? "Код кассы не задан: номера продаж остаются в обычном виде."
                    : $"Сохранено. Новые продажи получат номера вида NC-{TerminalCode}-ГГГГММДД-0001. Уже созданные номера не меняются.";
            }
            catch (ValidationException ex) { Error = ex.Message; }
        }

        private void CreateNow()
        {
            Error = null; Message = null;
            try
            {
                var r = OperationDialog.Run("Создаём резервную копию…", () => _ctx.Backup.Create(BackupKind.Manual));
                if (r.FullSuccess) { Message = "Резервная копия создана" + (r.ExternalPath != null ? " и скопирована во внешнюю папку." : ".") + "\n" + r.LocalPath; _ctx.BackupState.SetError(null); }
                else Error = "Копия создана только на этом компьютере. Внешняя папка недоступна: " + r.ExternalError;
            }
            catch (Exception ex) { Error = "Не удалось создать копию: " + ex.Message; }
            Refresh();
        }

        private void Restore(string zipPath)
        {
            Error = null; Message = null;
            RestoreResult r = null;
            try
            {
                // 1) Проверка копии и что будет потеряно — до любого вопроса и до любых изменений.
                var p = OperationDialog.Run("Проверяем архив…", () => _ctx.Backup.Preview(zipPath));
                var date = p.BackupCreatedUtc.HasValue ? p.BackupCreatedUtc.Value.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "неизвестна";
                var lost = p.CurrentUnreadable
                    ? "Текущая база повреждена — посчитать операции после копии нельзя."
                    : $"После этой копии в текущих данных: продаж — {p.SalesAfter} на {new Money(p.SalesAfterTotalMinor)}, возвратов — {p.RefundsAfter}, внесений и изъятий — {p.MovementsAfter}.\n" +
                      (p.SalesAfter + p.RefundsAfter + p.MovementsAfter > 0 ? "Эти операции ПРОПАДУТ из рабочих данных (останутся только в копии «Перед восстановлением»).\n" : "") +
                      (p.OpenShifts > 0 ? $"Открытых смен сейчас: {p.OpenShifts}. Лучше сначала закрыть их.\n" : "");
                if (MessageBox.Show($"Дата копии: {date}\n\n{lost}\nТекущие данные (продажи, каталог, фотографии) будут ЗАМЕНЕНЫ данными из копии.\n" +
                        "Перед заменой программа сохранит копию текущих данных.\n\nПродолжить?",
                        "Восстановление из копии", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;

                // 2) Повторный ввод пароля владельца.
                var pwd = Prompt.AskPassword("Подтверждение владельца", "Введите ваш пароль, чтобы восстановить данные из копии.");
                if (pwd == null) return;
                _ctx.Auth.Reauthenticate(_user, pwd, "backup_restore");

                r = OperationDialog.Run("Восстанавливаем базу и файлы…", () => _ctx.Backup.Restore(zipPath, _user.Id));
            }
            catch (ValidationException ex) { Error = ex.Message; return; }
            catch (Exception ex) { Error = "Восстановление не выполнено, текущие данные не изменены: " + ex.Message; return; }

            // База уже заменена: программу нужно перезапустить в любом случае, даже при частичном восстановлении.
            var text = (r.IsPartial ? "Данные восстановлены ЧАСТИЧНО:\n" + string.Join("\n", r.Warnings) : "Данные восстановлены.")
                       + (r.Note != null ? "\n" + r.Note : "") + "\n\nПрограмма сейчас закроется. Запустите её снова.";
            MessageBox.Show(text, "Восстановление", MessageBoxButton.OK, r.IsPartial ? MessageBoxImage.Warning : MessageBoxImage.Information);
            Application.Current.Shutdown();
        }
    }
}
