using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Reactive query over the Mobile-parity database: emits the current result, then re-runs and emits
/// whenever a transaction that touches a watched table commits. The Windows equivalent of Room's
/// <c>Flow</c> queries; invalidation-driven, never polling.
/// </summary>
public sealed class MobileFlow<T> : IObservable<T>
{
    private readonly MobileDatabase _database;
    private readonly Func<SqliteConnection, CancellationToken, Task<T>> _query;
    private readonly HashSet<string> _tables;

    internal MobileFlow(
        MobileDatabase database,
        Func<SqliteConnection, CancellationToken, Task<T>> query,
        IEnumerable<string> tables)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
        _query = query ?? throw new ArgumentNullException(nameof(query));
        _tables = new HashSet<string>(tables.Where(t => !string.IsNullOrEmpty(t)), StringComparer.Ordinal);
    }

    public IDisposable Subscribe(IObserver<T> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        return new Subscription(_database, _query, _tables, observer);
    }

    private sealed class Subscription : IDisposable
    {
        private readonly MobileDatabase _database;
        private readonly Func<SqliteConnection, CancellationToken, Task<T>> _query;
        private readonly HashSet<string> _tables;
        private readonly IObserver<T> _observer;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly CancellationTokenSource _cancellation = new();
        private bool _disposed;

        public Subscription(
            MobileDatabase database,
            Func<SqliteConnection, CancellationToken, Task<T>> query,
            HashSet<string> tables,
            IObserver<T> observer)
        {
            _database = database;
            _query = query;
            _tables = tables;
            _observer = observer;
            _database.TableChanged += OnTableChanged;
            _ = RequeryAsync();
        }

        private void OnTableChanged(string table)
        {
            if (_disposed)
            {
                return;
            }

            if (table != "*" && _tables.Count > 0 && !_tables.Contains(table))
            {
                return;
            }

            _ = RequeryAsync();
        }

        private async Task RequeryAsync()
        {
            if (_disposed)
            {
                return;
            }

            // SQLite's commit hook runs immediately before committing; let sqlite3_step return first.
            await Task.Yield();

            if (_disposed)
            {
                return;
            }

            try
            {
                await _gate.WaitAsync(_cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                if (_disposed)
                {
                    return;
                }

                await using var connection = await _database.OpenAsync(_cancellation.Token).ConfigureAwait(false);
                var result = await _query(connection, _cancellation.Token).ConfigureAwait(false);
                if (!_disposed)
                {
                    _observer.OnNext(result);
                }
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
                // Unsubscribed while re-querying.
            }
            catch (Exception ex)
            {
                if (!_disposed)
                {
                    _observer.OnError(ex);
                }
            }
            finally
            {
                try
                {
                    _gate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _database.TableChanged -= OnTableChanged;
            _cancellation.Cancel();
        }
    }
}
