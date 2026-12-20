using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Notikikassa.Data;

namespace Notikikassa.Desktop.ViewModels
{
    public abstract class ThumbnailRow : ViewModelBase
    {
        public System.Windows.Media.ImageSource Thumb { get; private set; }

        public async void LoadImage(Services.ImageStore store, string path, CancellationToken token)
        {
            try
            {
                var image = await store.ThumbnailAsync(path, token);
                if (token.IsCancellationRequested) return;
                Thumb = image;
                Raise(nameof(Thumb));
            }
            catch (OperationCanceledException) { }
            catch (Exception) { /* A broken thumbnail must never block a sale. */ }
        }
    }

    public sealed class CatalogPager : ViewModelBase
    {
        private CancellationTokenSource _images = new CancellationTokenSource();
        public CancellationToken ImageToken => _images.Token;
        private int _page, _revision;
        private bool _next, _loading;
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        public RelayCommand Previous { get; }
        public RelayCommand Next { get; }
        public string Label => _loading ? "Поиск…" : "Стр. " + (_page + 1);

        public CatalogPager(Action<int> load)
        {
            Previous = new RelayCommand(() => load(_page - 1), () => !_loading && _page > 0);
            Next = new RelayCommand(() => load(_page + 1), () => !_loading && _next);
        }

        public void Invalidate()
        {
            _images.Cancel();
            _images.Dispose();
            _images = new CancellationTokenSource();
            _revision++;
            _loading = true;
            Raise(nameof(Label));
            CommandManager.InvalidateRequerySuggested();
        }

        public async void Load(int page, Func<List<CatalogHit>> query, Action<List<CatalogHit>> render, Action<string> error)
        {
            Invalidate();
            int revision = _revision;
            await _gate.WaitAsync();
            try
            {
                if (revision != _revision) return;
                var rows = await Task.Run(query);
                if (revision != _revision) return;
                _page = page;
                _next = rows.Count > CatalogBrowser.PageSize;
                render(rows.Take(CatalogBrowser.PageSize).ToList());
            }
            catch (Exception)
            {
                if (revision == _revision) error("Не удалось загрузить каталог. Повторите поиск.");
            }
            finally
            {
                _gate.Release();
                if (revision == _revision)
                {
                    _loading = false;
                    Raise(nameof(Label));
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }
    }
}
