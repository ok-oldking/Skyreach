namespace LiveAI.Core.Voice;

/// <summary>
/// Accessible names in Codex Desktop, which follow its display language. Copied from the
/// app's own locale files (chatgptConversations.readAloud.*, codex.conversation.roleHeading.*
/// and chatgptConversations.sidebar.chatsInProject).
/// </summary>
public static class CodexDesktopLabels
{
    private sealed record Labels(string Play, string Stop, string Loading, string User, string Assistant, string Chats);

    private static readonly Labels[] All =
    [
        new("Read aloud", "Stop reading aloud", "Loading audio…", "You said:", "ChatGPT said:", "Chats in {0}"),
        new("朗读", "停止朗读", "正在加载音频…", "你说：", "ChatGPT 说：", "{0} 中的聊天"),
        new("朗讀", "停止朗讀", "正在載入音訊…", "你說：", "ChatGPT 說：", "{0} 中的對話"),
        new("読み上げ", "読み上げを停止", "音声を読み込み中…", "あなたの発言:", "ChatGPT の発言:", "{0}のチャット"),
        new("소리 내어 읽기", "소리 내어 읽기 중지", "오디오 불러오는 중…", "내가 한 말:", "ChatGPT 답변:", "{0}에서 진행된 채팅"),
        new("Vorlesen", "Vorlesen stoppen", "Audio wird geladen…", "Du hast gesagt:", "ChatGPT hat gesagt:", "Chats in {0}"),
        new("Leer en voz alta", "Detener lectura en voz alta", "Cargando audio…", "Dijiste:", "ChatGPT dijo:", "Chats en {0}"),
        new("Leer en voz alta", "Detener lectura en voz alta", "Cargando audio…", "Tú dijiste:", "ChatGPT dijo:", "Chats en {0}"),
        new("Lire à voix haute", "Arrêter la lecture à voix haute", "Chargement de l’audio…", "Vous avez dit :", "ChatGPT a dit :", "Chats dans {0}"),
        new("Lire à voix haute", "Arrêter la lecture à voix haute", "Chargement de l’audio…", "Vous avez dit :", "ChatGPT a dit :", "Clavardages dans {0}"),
        new("Leggi ad alta voce", "Interrompi lettura ad alta voce", "Caricamento dell'audio…", "Hai detto:", "ChatGPT ha detto:", "Chat in {0}"),
        new("Ler em voz alta", "Parar leitura em voz alta", "Carregando áudio…", "Você disse:", "ChatGPT disse:", "Chats em {0}"),
        new("Ler em voz alta", "Parar leitura em voz alta", "A carregar áudio…", "O utilizador disse:", "O ChatGPT disse:", "Conversas em {0}"),
        new("Прочитать вслух", "Остановить чтение вслух", "Загрузка аудио…", "Вы сказали:", "ChatGPT сказал:", "Чаты в проекте «{0}»")
    ];

    private static HashSet<string> Names(Func<Labels, string> label) => All.Select(l => Clean(label(l))).ToHashSet();
    private static readonly HashSet<string> Play = Names(l => l.Play);
    private static readonly HashSet<string> Stop = Names(l => l.Stop);
    private static readonly HashSet<string> Loading = Names(l => l.Loading);
    private static readonly HashSet<string> User = Names(l => l.User);
    private static readonly HashSet<string> Assistant = [.. Names(l => l.Assistant), "Codex said:"];

    public static bool IsPlay(string? name) => name != null && Play.Contains(Clean(name));
    public static bool IsStop(string? name) => name != null && Stop.Contains(Clean(name));
    public static bool IsLoading(string? name) => name != null && Loading.Contains(Clean(name));
    public static bool IsUserHeading(string? name) => name != null && User.Contains(Clean(name));
    public static bool IsAssistantHeading(string? name) => name != null && Assistant.Contains(Clean(name));

    /// <summary>Possible names of the sidebar list that holds a project's chats.</summary>
    public static IReadOnlyList<string> ProjectChats(string project) =>
        All.Select(l => string.Format(l.Chats, project)).Distinct().ToArray();

    // French puts a no-break space before the colon.
    private static string Clean(string name) => name.Replace('\u00a0', ' ').Replace('\u202f', ' ').Trim();
}
