using TL;

namespace Hub.Dedup;

/// <summary>Запросы к Telegram, которые нужны поиску дублей. В тестах вместо него — поддельный Telegram.</summary>
public interface ITelegram
{
    /// <summary>Подключиться заново (после обрыва). Не удалось — исключение.</summary>
    Task Reconnect();
    Task<MessageBase[]> History(InputPeer peer, int offsetId, int addOffset, int limit);
    Task<MessageBase[]> ById(InputPeer peer, int[] ids);
    /// <summary>Удаляет у всех. Возвращает, сколько сообщений действительно удалено.</summary>
    Task<int> Delete(InputPeer peer, int[] ids);
    /// <summary>Пересылает без звука. Возвращает random_id → id новой копии для тех, что переслались.</summary>
    Task<Dictionary<long, int>> Forward(InputPeer from, int[] ids, long[] randomIds, InputPeer to, bool dropAuthor);
    Task SendToSelf(string text, long randomId);
    /// <summary>Свежие данные чата; null — не найден.</summary>
    Task<Chat?> Open(InputPeer peer);
    /// <summary>Id пользователя или канала по @имени; null — нет такого.</summary>
    Task<long?> ResolveId(string username);
    Task<Chat?> CreateChannel(string title, string about);
    Task<ChatList> LoadChats(IRequests via);
    /// <summary>Небольшая картинка сообщения (JPEG или WebP); null — нет.</summary>
    Task<byte[]?> Thumb(Message message);
}
