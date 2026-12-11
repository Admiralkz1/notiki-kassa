using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using Notikikassa.Core.Sync;

namespace Notikikassa.Data
{
    /// <summary>Transfers queued catalog photos after sales and catalog updates. The last downloaded file stays available on errors.</summary>
    public sealed class CatalogPhotoExchange : ICatalogPhotoExchange
    {
        private const int MaxBytes = 10 * 1024 * 1024;
        private const int BatchSize = 12;
        private readonly Db _db;
        private readonly string _directory;
        private readonly ICatalogPhotoTransport _transport;
        private long _uploadCursor;
        private long _downloadCursor;

        public CatalogPhotoExchange(Db db, string directory, ICatalogPhotoTransport transport)
        {
            _db = db;
            _directory = directory;
            _transport = transport;
        }

        public string Sync(SyncCredentials credentials)
        {
            string error = null;
            foreach (var row in Read(ref _downloadCursor, "type='product' AND is_active=1 AND crm_photo_hash IS NOT NULL"))
            {
                try { Apply(credentials, row); }
                catch (Exception ex) when (Recoverable(ex)) { error = "Получение фото из CRM: " + ex.Message; }
            }
            // Aliases can deactivate the original local card. Its photo still belongs to the imported product.
            foreach (var row in Read(ref _uploadCursor, "type='product' AND (local_photo_path IS NOT NULL OR (image_path IS NOT NULL AND image_path NOT LIKE 'crm-%'))"))
            {
                try { Upload(credentials, row); }
                catch (Exception ex) when (Recoverable(ex)) { error = "Загрузка фото в CRM: " + ex.Message; }
            }
            return error;
        }

        private void Upload(SyncCredentials credentials, PhotoRow row)
        {
            var local = row.Local ?? row.Current;
            var path = SafePath(local);
            if (path == null) return;
            var info = new FileInfo(path);
            if (!info.Exists) throw new IOException("Файл фото для " + row.Uid + " отсутствует.");
            if (info.Length > MaxBytes) throw new IOException("Фото для " + row.Uid + " больше 10 МБ.");
            var bytes = File.ReadAllBytes(path);
            var hash = Hash(bytes);
            if (row.Uploaded == hash) return;
            var result = _transport.UploadPhoto(credentials, row.Uid, hash, bytes);
            if (result == "unmapped") return; // mapped by the owner on a later cycle
            if (result == "full") throw new IOException("Галерея товара " + row.Uid + " заполнена.");
            if (result != "saved" && result != "archived") throw new IOException("CRM не подтвердила сохранение фото.");
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, "UPDATE catalog_items SET uploaded_photo_hash=@hash WHERE id=@id",
                "@hash", hash, "@id", row.Id))
                cmd.ExecuteNonQuery();
        }

        private void Apply(SyncCredentials credentials, PhotoRow row)
        {
            string name = null;
            if (row.Remote.Length != 0)
            {
                var currentPath = SafePath(row.Current);
                if (row.Current != null && row.Current.StartsWith("crm-" + row.Remote + ".", StringComparison.Ordinal)
                    && currentPath != null && File.Exists(currentPath)) return;
                var bytes = _transport.DownloadPhoto(credentials, row.Uid, row.Remote);
                if (bytes == null || bytes.Length > MaxBytes || Hash(bytes) != row.Remote)
                    throw new IOException("Контрольная сумма полученного фото не совпадает.");
                name = "crm-" + row.Remote + Extension(bytes);
                var destination = Path.Combine(_directory, name);
                Directory.CreateDirectory(_directory);
                var temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllBytes(temporary, bytes);
                    if (File.Exists(destination)) File.Replace(temporary, destination, null);
                    else File.Move(temporary, destination);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
            else if (row.Current == null || (row.Uploaded == null && !row.Current.StartsWith("crm-", StringComparison.Ordinal)))
            {
                return; // a standalone local photo may still be waiting to upload
            }

            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"UPDATE catalog_items SET
                    local_photo_path=COALESCE(local_photo_path, CASE WHEN image_path NOT LIKE 'crm-%' THEN image_path END),
                    image_path=@name WHERE id=@id AND crm_photo_hash=@hash",
                "@name", name, "@id", row.Id, "@hash", row.Remote))
                cmd.ExecuteNonQuery();
        }

        private List<PhotoRow> Read(ref long cursor, string condition)
        {
            var rows = new List<PhotoRow>();
            using (var c = _db.Open())
            using (var cmd = Sql.Cmd(c, @"SELECT id,uid,image_path,local_photo_path,crm_photo_hash,uploaded_photo_hash
                    FROM catalog_items WHERE id>@after AND " + condition + " ORDER BY id LIMIT @limit",
                "@after", cursor, "@limit", BatchSize))
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                    rows.Add(new PhotoRow
                    {
                        Id = reader.GetInt64(0), Uid = reader.GetString(1), Current = Db.Str(reader.GetValue(2)),
                        Local = Db.Str(reader.GetValue(3)), Remote = Db.Str(reader.GetValue(4)), Uploaded = Db.Str(reader.GetValue(5))
                    });
            cursor = rows.Count == BatchSize ? rows[rows.Count - 1].Id : 0;
            return rows;
        }

        private string SafePath(string name) =>
            string.IsNullOrEmpty(name) || Path.GetFileName(name) != name ? null : Path.Combine(_directory, name);

        private static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }

        private static string Extension(byte[] bytes)
        {
            var format = Core.Services.ImageValidator.Detect(bytes);
            if (format != Core.Services.ImageFormat.Unknown) return Core.Services.ImageValidator.Extension(format);
            if (bytes.Length >= 12 && System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF"
                && System.Text.Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP") return ".webp";
            throw new IOException("CRM вернула файл неизвестного формата.");
        }

        private static bool Recoverable(Exception error) => error is IOException || error is UnauthorizedAccessException
            || error is SyncTransportException syncError && (syncError.Kind == SyncFailureKind.Refused || syncError.Kind == SyncFailureKind.Transient);

        private sealed class PhotoRow
        {
            public long Id;
            public string Uid, Current, Local, Remote, Uploaded;
        }
    }
}
