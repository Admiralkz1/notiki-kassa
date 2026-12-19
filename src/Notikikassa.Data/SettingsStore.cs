using System;
using System.IO;
using System.Text;
using Notikikassa.Core.Backup;

namespace Notikikassa.Data
{
    /// <summary>Настройки в %ProgramData%\Notikikassa\settings.ini; запись через временный файл.</summary>
    public class SettingsStore
    {
        private readonly string _file;
        public SettingsStore(string file) { _file = file; }
        public string FilePath => _file;

        private static readonly object Gate = new object();

        public AppSettings Load()
        {
            lock (Gate)
            {
                try { return Read(_file); }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { return new AppSettings(); }
                catch (InvalidDataException) { return Read(_file + ".previous"); }
                try { return Read(_file + ".previous"); }
                catch (FileNotFoundException) { return new AppSettings(); }
            }
        }

        private static AppSettings Read(string path)
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(text)) throw new InvalidDataException("Пустой файл настроек кассы.");
            return AppSettings.Parse(text);
        }

        public AppSettings Update(Action<AppSettings> change)
        {
            lock (Gate)
            {
                var settings = Load();
                change(settings);
                Save(settings);
                return settings;
            }
        }

        public void Save(AppSettings settings)
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_file)));
                var tmp = _file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    var bytes = new UTF8Encoding(false).GetBytes(settings.ToText());
                    using (var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        file.Write(bytes, 0, bytes.Length);
                        file.Flush(true);
                    }
                    if (!File.Exists(_file)) File.Move(tmp, _file);
                    else
                    {
                        string backup = _file + ".previous";
                        try { Read(_file); }
                        catch (InvalidDataException) { backup = null; }
                        File.Replace(tmp, _file, backup);
                    }
                }
                finally { if (File.Exists(tmp)) File.Delete(tmp); }
            }
        }
    }
}
