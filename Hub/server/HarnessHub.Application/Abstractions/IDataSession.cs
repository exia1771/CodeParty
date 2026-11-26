namespace HarnessHub.Application.Abstractions;

/// <summary>
/// One short unit of work. Write sessions begin with BEGIN IMMEDIATE and serialize writers;
/// readers use a short read transaction. A session is never shared across threads.
/// </summary>
public interface IDataSession : IAsyncDisposable
{
    IQueryable<T> Query<T>() where T : class;

    IQueryable<T> QueryNoTracking<T>() where T : class;

    void Add<T>(T entity) where T : class;

    void Remove<T>(T entity) where T : class;

    Task SaveChangesAsync(CancellationToken cancellationToken);

    Task CommitAsync(CancellationToken cancellationToken);
}

public interface IDataSessionFactory
{
    Task<IDataSession> BeginReadAsync(CancellationToken cancellationToken);

    Task<IDataSession> BeginWriteAsync(CancellationToken cancellationToken);
}
