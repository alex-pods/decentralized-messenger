namespace MessengerDesktop.Local;

/// <summary>
/// Файловый кэш скачанных вложений с LRU-очисткой по суммарному размеру.
/// </summary>
public sealed class AttachmentCache : IDisposable
{
    private const long DefaultCapacityBytes = 100 * 1024 * 1024;

    private readonly string _directory;
    private readonly long _capacityBytes;

    public AttachmentCache(LocalStoreKey key, long capacityBytes = DefaultCapacityBytes)
        : this(Path.Combine(Path.GetDirectoryName(LocalStore.DbPath(key))!, "attachments"), capacityBytes) { }

    public AttachmentCache(string directory, long capacityBytes = DefaultCapacityBytes)
    {
        _capacityBytes = capacityBytes;
        _directory = directory;
        Directory.CreateDirectory(_directory);
    }

    public string PathFor(long attachmentId) => Path.Combine(_directory, attachmentId.ToString());

    public byte[]? Get(long attachmentId)
    {
        var path = PathFor(attachmentId);
        if (!File.Exists(path)) return null;
        File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
        return File.ReadAllBytes(path);
    }

    public void Put(long attachmentId, byte[] data)
    {
        var path = PathFor(attachmentId);
        File.WriteAllBytes(path, data);
        EvictIfNeeded();
    }

    public void Clear()
    {
        if (!Directory.Exists(_directory)) return;
        foreach (var file in Directory.EnumerateFiles(_directory))
        {
            try { File.Delete(file); }
            catch { /* игнорируем ошибки удаления */ }
        }
    }

    public void Dispose()
    {
        // Оставляем файлы на диске до явной очистки или смены аккаунта.
    }

    private void EvictIfNeeded()
    {
        var files = Directory.EnumerateFiles(_directory)
            .Select(p => new FileInfo(p))
            .OrderBy(f => f.LastAccessTimeUtc)
            .ToList();

        var total = files.Sum(f => f.Length);
        while (total > _capacityBytes && files.Count > 0)
        {
            var oldest = files[0];
            files.RemoveAt(0);
            try
            {
                File.Delete(oldest.FullName);
                total -= oldest.Length;
            }
            catch { /* игнорируем ошибки удаления */ }
        }
    }
}
