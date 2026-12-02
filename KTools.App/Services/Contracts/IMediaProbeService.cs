// -*- coding: utf-8 -*-
using System.Threading;
using System.Threading.Tasks;

using KTools_App.Core;

namespace KTools_App.Services.Contracts;

/// <summary>
/// Интерфейс сервиса фонового анализа структуры и метаданных медиафайлов.
/// </summary>
public interface IMediaProbeService
{
    /// <summary>
    /// Асинхронно анализирует медиафайл и возвращает его структуру (дорожки, вложения, длительность).
    /// Отмена через токен прерывает ожидание и возвращает null без запуска новых процессов.
    /// </summary>
    Task<MediaStructure?> ProbeAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Отменяет активный зонд указанного файла, не затрагивая остальные зонды.
    /// Вызывается при удалении элемента из очереди, чтобы зонд не добегал
    /// до конца, а слот семафора освобождался сразу. Без активного зонда ничего не делает.
    /// </summary>
    void CancelProbe(string filePath);

    /// <summary>
    /// Дополнительно обогащает названия дорожек из ffprobe, если они отсутствуют.
    /// Вызывается точечно по запросу для предотвращения замедления первичного сканирования.
    /// </summary>
    /// <param name="structure">Структура с путём файла для дополнительного зондирования.</param>
    /// <param name="cancellationToken">Токен отмены (ишью #122): прерванный вызов не ждёт процесс.</param>
    Task EnrichTrackNamesAsync(MediaStructure structure, CancellationToken cancellationToken = default);
}
