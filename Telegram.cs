using System.Text;
using System.Text.Json;

namespace SafeKids;

public class Tg
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(70) };
    readonly string token;
    public Tg(string token) { this.token = token.Trim(); }

    async Task<JsonElement> Call(string method, object payload)
    {
        var body = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await Http.PostAsync($"https://api.telegram.org/bot{token}/{method}", body);
        var s = await resp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(s);
        if (!doc.RootElement.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
        {
            var desc = doc.RootElement.TryGetProperty("description", out var d) ? d.GetString() : s;
            throw new Exception($"{method}: {desc}");
        }
        return doc.RootElement.GetProperty("result").Clone();
    }

    public Task<JsonElement> GetMe() => Call("getMe", new { });

    public Task<JsonElement> GetUpdates(long offset, int timeout) =>
        Call("getUpdates", new { offset, timeout, allowed_updates = new[] { "message", "callback_query" } });

    public Task<JsonElement> Send(long chat, string text) => Call("sendMessage", new { chat_id = chat, text });

    public Task<JsonElement> Send(long chat, string text, object markup) =>
        Call("sendMessage", new { chat_id = chat, text, reply_markup = markup });

    public Task Answer(string id, string text) => Call("answerCallbackQuery", new { callback_query_id = id, text });

    public Task Edit(long chat, long messageId, string text) =>
        Call("editMessageText", new { chat_id = chat, message_id = messageId, text });

    public Task Edit(long chat, long messageId, string text, object markup) =>
        Call("editMessageText", new { chat_id = chat, message_id = messageId, text, reply_markup = markup });

    public Task Delete(long chat, long messageId) =>
        Call("deleteMessage", new { chat_id = chat, message_id = messageId });

    public Task SetCommands() => Call("setMyCommands", new
    {
        commands = new[]
        {
            new { command = "status", description = "Что сейчас с компьютером" },
            new { command = "give", description = "Добавить минуты к балансу: /give 30" },
            new { command = "open", description = "Открыть сейчас: /open 30" },
            new { command = "lock", description = "Наказание: заблокировать до конца дня" },
            new { command = "hours", description = "Разрешённые часы" },
            new { command = "limit", description = "Лимит в день: /limit 3ч" },
            new { command = "closed", description = "Тренировки: /closed вт,чт 17:00-18:30" },
            new { command = "readcap", description = "Максимум за чтение: /readcap 60" },
            new { command = "pin", description = "Сменить PIN: /pin 1234" },
            new { command = "read", description = "Чтение вслух: итоги и настройки" },
            new { command = "books", description = "Книги для чтения" },
            new { command = "page", description = "С какой страницы продолжить книгу: /page 1 37" },
            new { command = "update", description = "Проверить и установить обновление" },
            new { command = "help", description = "Помощь" },
        }
    });

    public async Task<byte[]> Download(string fileId)
    {
        var f = await Call("getFile", new { file_id = fileId });
        var path = f.Str("file_path") ?? throw new Exception("Telegram не отдал файл");
        return await Http.GetByteArrayAsync($"https://api.telegram.org/file/bot{token}/{path}");
    }

    public static object Btn(string text, string data) => new { text, callback_data = data };

    public static readonly object ParentKeyboard = new
    {
        keyboard = new[]
        {
            new[] { new { text = "📊 Статус" }, new { text = "📅 Правила" } },
            new[] { new { text = "🔓 Открыть на 1 час" }, new { text = "🔒 Заблокировать" } },
            new[] { new { text = "📖 Чтение" } },
        },
        resize_keyboard = true
    };
}

public static class Json
{
    public static string Str(this JsonElement e, params string[] path)
    {
        foreach (var p in path) { if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return null; }
        return e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString();
    }

    public static long Long(this JsonElement e, params string[] path)
    {
        foreach (var p in path) { if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(p, out e)) return 0; }
        return e.ValueKind == JsonValueKind.Number ? e.GetInt64() : 0;
    }
}
