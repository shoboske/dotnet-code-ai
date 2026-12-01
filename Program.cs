// =============================================================================
// dotnet code — Terminal.Gui v2 TUI Edition
// =============================================================================

using System.ClientModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using OpenAI.Chat;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using Attribute = Terminal.Gui.Drawing.Attribute;

// ── Configuration ────────────────────────────────────────────────────────────

var config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .AddJsonFile("appsettings.Local.json", optional: true)
    .Build();

var apiKey = config["LLM:ApiKey"]
    ?? throw new InvalidOperationException("Set LLM:ApiKey in appsettings.json");
var model = config["LLM:Model"] ?? "anthropic/claude-sonnet-4-20250514";
var baseUrl = config["LLM:BaseUrl"] ?? "https://openrouter.ai/api/v1";

var credential = new ApiKeyCredential(apiKey);
var clientOptions = new OpenAI.OpenAIClientOptions { Endpoint = new Uri(baseUrl) };
var chatClient = new OpenAI.OpenAIClient(credential, clientOptions).GetChatClient(model);

// ── Path Helper ──────────────────────────────────────────────────────────────

static string ResolveAbsPath(string path)
{
    if (Path.IsPathRooted(path))
        return Path.GetFullPath(path);
    return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), path));
}

// ── Tool 1: Read File ────────────────────────────────────────────────────────

static string ReadFileTool(string filename)
{
    var fullPath = ResolveAbsPath(filename);
    return JsonSerializer.Serialize(new { file_path = fullPath, content = File.ReadAllText(fullPath) });
}

// ── Tool 2: List Files ───────────────────────────────────────────────────────

static string ListFilesTool(string path)
{
    var fullPath = ResolveAbsPath(path);
    var entries = Directory.GetFileSystemEntries(fullPath)
        .Select(e => new { filename = Path.GetFileName(e), type = Directory.Exists(e) ? "dir" : "file" })
        .ToArray();
    return JsonSerializer.Serialize(new { path = fullPath, files = entries });
}

// ── Tool 3: Edit File ────────────────────────────────────────────────────────

static string EditFileTool(string path, string oldStr, string newStr)
{
    var fullPath = ResolveAbsPath(path);
    if (string.IsNullOrEmpty(oldStr))
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(fullPath, newStr);
        return JsonSerializer.Serialize(new { path = fullPath, action = "created_file" });
    }
    var original = File.ReadAllText(fullPath);
    var index = original.IndexOf(oldStr, StringComparison.Ordinal);
    if (index == -1)
        return JsonSerializer.Serialize(new { path = fullPath, action = "old_str not found" });
    File.WriteAllText(fullPath, original[..index] + newStr + original[(index + oldStr.Length)..]);
    return JsonSerializer.Serialize(new { path = fullPath, action = "edited" });
}

// ── Tool Definitions (JSON Schema for the LLM) ──────────────────────────────

ChatTool readFileDef = ChatTool.CreateFunctionTool(
    functionName: "read_file",
    functionDescription: "Gets the full content of a file. Use this to see existing code before editing.",
    functionParameters: BinaryData.FromString("""
    {
        "type": "object",
        "properties": {
            "filename": { "type": "string", "description": "The path to the file to read." }
        },
        "required": ["filename"]
    }
    """)
);

ChatTool listFilesDef = ChatTool.CreateFunctionTool(
    functionName: "list_files",
    functionDescription: "Lists all files and directories at a given path.",
    functionParameters: BinaryData.FromString("""
    {
        "type": "object",
        "properties": {
            "path": { "type": "string", "description": "The directory path to list files from." }
        },
        "required": ["path"]
    }
    """)
);

ChatTool editFileDef = ChatTool.CreateFunctionTool(
    functionName: "edit_file",
    functionDescription: "Edits a file by replacing old_str with new_str. Empty old_str creates/overwrites the file.",
    functionParameters: BinaryData.FromString("""
    {
        "type": "object",
        "properties": {
            "path":    { "type": "string", "description": "The file path." },
            "old_str": { "type": "string", "description": "The string to find and replace. Empty = create file." },
            "new_str": { "type": "string", "description": "The replacement string or full file content." }
        },
        "required": ["path", "old_str", "new_str"]
    }
    """)
);

// ── Tool Executor ────────────────────────────────────────────────────────────

static string ExecuteTool(ChatToolCall toolCall)
{
    var args = JsonDocument.Parse(toolCall.FunctionArguments).RootElement;
    return toolCall.FunctionName switch
    {
        "read_file" => ReadFileTool(args.GetProperty("filename").GetString()!),
        "list_files" => ListFilesTool(args.GetProperty("path").GetString()!),
        "edit_file" => EditFileTool(
            args.GetProperty("path").GetString()!,
            args.GetProperty("old_str").GetString()!,
            args.GetProperty("new_str").GetString()!),
        _ => JsonSerializer.Serialize(new { error = $"Unknown tool: {toolCall.FunctionName}" })
    };
}

// ── System Prompt ────────────────────────────────────────────────────────────

const string SystemPrompt = """
    You are a coding assistant whose goal is to help solve coding tasks.
    You have access to tools for reading files, listing directories, and editing files.
    Use them as needed to accomplish the user's requests.
    When editing files, always read them first so you know the current contents.
    After making changes, briefly confirm what you did.
    """;

// ═════════════════════════════════════════════════════════════════════════════
// Terminal.Gui Application — dotnet code (OpenCode-style UI)
// ═════════════════════════════════════════════════════════════════════════════

using var app = Application.Create().Init();

// ── State ────────────────────────────────────────────────────────────────────

var conversationLog = new StringBuilder();
List<ChatMessage> conversation = [new SystemChatMessage(SystemPrompt)];
var isProcessing = false;
var totalTokensIn = 0;
var totalTokensOut = 0;
var modelShort = model.Contains('/') ? model[(model.LastIndexOf('/') + 1)..] : model;
var cwd = Directory.GetCurrentDirectory();
var cwdShort = Path.GetFileName(cwd) ?? cwd;
const string AppVersion = "0.1.0";
var hasConversation = false;

// ── ASCII Logo ───────────────────────────────────────────────────────────────

const string Logo = """
           __      __              __
      ____/ /___  / /_____  ___  / /_
     / __  / __ \/ __/ __ \/ _ \/ __/
    / /_/ / /_/ / /_/ / / /  __/ /_
    \__,_/\____/\__/_/ /_/\___/\__/
                         __
           _________  __/ /__
          / ___/ __ \/ __  / _ \
         / /__/ /_/ / /_/ /  __/
         \___/\____/\__,_/\___/
    """;

// ── Schemes ──────────────────────────────────────────────────────────────────

var darkScheme = new Scheme
{
    Normal = new Attribute(Color.White, Color.Black),
    Focus = new Attribute(Color.White, Color.Black),
    HotNormal = new Attribute(Color.Cyan, Color.Black),
    HotFocus = new Attribute(Color.Cyan, Color.Black),
    Disabled = new Attribute(Color.DarkGray, Color.Black),
};
var dimScheme = new Scheme
{
    Normal = new Attribute(Color.DarkGray, Color.Black),
    Focus = new Attribute(Color.DarkGray, Color.Black),
};
var cyanScheme = new Scheme
{
    Normal = new Attribute(Color.Cyan, Color.Black),
    Focus = new Attribute(Color.Cyan, Color.Black),
};
var greenScheme = new Scheme
{
    Normal = new Attribute(Color.Green, Color.Black),
    Focus = new Attribute(Color.Green, Color.Black),
};
var inputBoxScheme = new Scheme
{
    Normal = new Attribute(Color.White, new Color(30, 30, 30)),
    Focus = new Attribute(Color.White, new Color(30, 30, 30)),
    HotNormal = new Attribute(Color.Cyan, new Color(30, 30, 30)),
    HotFocus = new Attribute(Color.Cyan, new Color(30, 30, 30)),
    Disabled = new Attribute(Color.Black, new Color(30, 30, 30)),
};
var inputFrameScheme = new Scheme
{
    Normal = new Attribute(Color.DarkGray, Color.Black),
    Focus = new Attribute(new Color(70, 130, 180), Color.Black),
    HotNormal = new Attribute(Color.DarkGray, Color.Black),
    HotFocus = new Attribute(new Color(70, 130, 180), Color.Black),
};

// ── Root Window ──────────────────────────────────────────────────────────────

var mainWindow = new Window { Title = "", BorderStyle = LineStyle.None };
mainWindow.SetScheme(darkScheme);

// ── Logo View (centered, shown initially) ────────────────────────────────────

var logoLines = Logo.Split('\n');
var logoHeight = logoLines.Length;
var logoWidth = logoLines.Max(l => l.Length);

var logoLabel = new Label
{
    X = Pos.Center(),
    Y = Pos.Percent(18),
    Width = logoWidth,
    Height = logoHeight,
    Text = Logo,
};
logoLabel.SetScheme(dimScheme);

// ── Chat View (hidden initially, shown when conversation starts) ─────────────

var chatView = new TextView
{
    X = 2,
    Y = 0,
    Width = Dim.Fill(2),
    Height = Dim.Fill(6),
    ReadOnly = true,
    WordWrap = true,
    Text = "",
    Visible = false,
};
chatView.SetScheme(darkScheme);

// ── Input Area (centered frame like OpenCode) ────────────────────────────────

var inputFrame = new FrameView
{
    X = Pos.Center(),
    Y = Pos.Center() + 2,
    Width = Dim.Percent(75),
    Height = 5,
    Title = "",
    BorderStyle = LineStyle.Rounded,
};
inputFrame.SetScheme(inputFrameScheme);

var inputField = new TextField
{
    X = 1,
    Y = 0,
    Width = Dim.Fill(1),
    Text = "",
};
inputField.SetScheme(inputBoxScheme);

var inputModelInfo = new Label
{
    X = 1,
    Y = 2,
    Text = $"  {modelShort}",
};
inputModelInfo.SetScheme(dimScheme);

var inputProviderLabel = new Label
{
    X = Pos.Right(inputModelInfo) + 2,
    Y = 2,
    Text = "OpenRouter",
};
inputProviderLabel.SetScheme(dimScheme);

inputFrame.Add(inputField, inputModelInfo, inputProviderLabel);

// ── Hints (below input frame) ────────────────────────────────────────────────

var hintsLabel = new Label
{
    X = Pos.Center(),
    Y = Pos.Bottom(inputFrame) + 1,
    Text = "enter send   ctrl+q quit",
};
hintsLabel.SetScheme(dimScheme);

// ── Tip (below hints, like OpenCode) ─────────────────────────────────────────

var tipLabel = new Label
{
    X = Pos.Center(),
    Y = Pos.Bottom(inputFrame) + 3,
    Text = "",
};
tipLabel.SetScheme(dimScheme);

string[] tips =
[
    "\u25cf Tip  Type a coding task to get started",
    "\u25cf Tip  The agent can read, list, and edit files",
    "\u25cf Tip  All file paths are resolved relative to the working directory",
];
tipLabel.Text = tips[Random.Shared.Next(tips.Length)];

// ── Footer ───────────────────────────────────────────────────────────────────

var footerLeft = new Label
{
    X = 1,
    Y = Pos.AnchorEnd(1),
    Text = $"~\\{cwdShort}",
};
footerLeft.SetScheme(dimScheme);

var footerRight = new Label
{
    X = Pos.AnchorEnd(AppVersion.Length + 2),
    Y = Pos.AnchorEnd(1),
    Text = AppVersion,
};
footerRight.SetScheme(dimScheme);

// ── Status indicator (bottom left, overlaps footerLeft when processing) ──────

var statusLabel = new Label
{
    X = 1,
    Y = Pos.AnchorEnd(1),
    Text = "",
    Visible = false,
};
statusLabel.SetScheme(greenScheme);

var tokenLabel = new Label
{
    X = Pos.AnchorEnd(24),
    Y = Pos.AnchorEnd(1),
    Text = "",
    Visible = false,
};
tokenLabel.SetScheme(dimScheme);

// ── Assemble ─────────────────────────────────────────────────────────────────

mainWindow.Add(
    logoLabel, chatView,
    inputFrame, hintsLabel, tipLabel,
    footerLeft, footerRight, statusLabel, tokenLabel
);

// ── UI Helpers ───────────────────────────────────────────────────────────────

void SwitchToConversationMode()
{
    if (hasConversation) return;
    hasConversation = true;

    app.Invoke(() =>
    {
        // Hide the welcome screen elements
        logoLabel.Visible = false;
        tipLabel.Visible = false;
        hintsLabel.Visible = false;

        // Show chat view
        chatView.Visible = true;

        // Move input frame to bottom
        inputFrame.X = 2;
        inputFrame.Y = Pos.AnchorEnd(5);
        inputFrame.Width = Dim.Fill(2);
        inputFrame.Height = 3;

        // Hide the model info row inside the input frame (save space)
        inputModelInfo.Visible = false;
        inputProviderLabel.Visible = false;

        // Show status and tokens in footer
        statusLabel.Visible = true;
        tokenLabel.Visible = true;
    });
}

void AppendToChat(string text)
{
    app.Invoke(() =>
    {
        conversationLog.Append(text);
        chatView.Text = conversationLog.ToString();
        chatView.MoveEnd();
    });
}

void SetStatus(string text, Color color)
{
    app.Invoke(() =>
    {
        statusLabel.Text = text;
        statusLabel.SetScheme(new Scheme
        {
            Normal = new Attribute(color, Color.Black),
            Focus = new Attribute(color, Color.Black),
        });
    });
}

void UpdateTokens()
{
    app.Invoke(() =>
    {
        tokenLabel.Text = $"tokens: {totalTokensIn} / {totalTokensOut}";
    });
}

// ── Agent Loop ───────────────────────────────────────────────────────────────

async Task RunAgentLoop()
{
    while (true)
    {
        SetStatus("\u25cf Thinking\u2026", Color.Yellow);

        var opts = new ChatCompletionOptions();
        opts.Tools.Add(readFileDef);
        opts.Tools.Add(listFilesDef);
        opts.Tools.Add(editFileDef);

        var stream = chatClient.CompleteChatStreamingAsync(conversation, opts);

        var streamedContent = new StringBuilder();
        var toolCallIdsByIndex = new Dictionary<int, string>();
        var toolCallNamesByIndex = new Dictionary<int, StringBuilder>();
        var toolCallArgsByIndex = new Dictionary<int, StringBuilder>();
        ChatFinishReason? finishReason = null;
        bool headerPrinted = false;

        await foreach (var update in stream)
        {
            if (update.FinishReason.HasValue)
                finishReason = update.FinishReason;

            if (update.Usage is not null)
            {
                totalTokensIn += update.Usage.InputTokenCount;
                totalTokensOut += update.Usage.OutputTokenCount;
                UpdateTokens();
            }

            foreach (var tcUpdate in update.ToolCallUpdates)
            {
                var idx = tcUpdate.Index;
                if (tcUpdate.ToolCallId is not null)
                    toolCallIdsByIndex[idx] = tcUpdate.ToolCallId;
                if (tcUpdate.FunctionName is not null)
                {
                    toolCallNamesByIndex.TryAdd(idx, new StringBuilder());
                    toolCallNamesByIndex[idx].Append(tcUpdate.FunctionName);
                }
                if (tcUpdate.FunctionArgumentsUpdate is not null)
                {
                    toolCallArgsByIndex.TryAdd(idx, new StringBuilder());
                    toolCallArgsByIndex[idx].Append(tcUpdate.FunctionArgumentsUpdate);
                }
            }

            foreach (var contentPart in update.ContentUpdate)
            {
                if (contentPart.Kind == ChatMessageContentPartKind.Text)
                {
                    if (!headerPrinted)
                    {
                        AppendToChat("\n  \u2590 Assistant\n\n");
                        headerPrinted = true;
                    }
                    AppendToChat(contentPart.Text);
                    streamedContent.Append(contentPart.Text);
                }
            }
        }

        if (headerPrinted)
            AppendToChat("\n");

        var toolCalls = toolCallIdsByIndex.Keys
            .OrderBy(i => i)
            .Select(i => ChatToolCall.CreateFunctionToolCall(
                toolCallIdsByIndex[i],
                toolCallNamesByIndex.GetValueOrDefault(i)?.ToString() ?? "",
                BinaryData.FromString(toolCallArgsByIndex.GetValueOrDefault(i)?.ToString() ?? "{}")
            ))
            .ToList();

        if (toolCalls.Count > 0)
        {
            var assistantMsg = new AssistantChatMessage(toolCalls);
            if (streamedContent.Length > 0)
                assistantMsg.Content.Add(ChatMessageContentPart.CreateTextPart(streamedContent.ToString()));
            conversation.Add(assistantMsg);
        }
        else
        {
            conversation.Add(new AssistantChatMessage(streamedContent.ToString()));
        }

        if (finishReason == ChatFinishReason.ToolCalls && toolCalls.Count > 0)
        {
            foreach (var toolCall in toolCalls)
            {
                var argsStr = toolCall.FunctionArguments.ToString();
                if (argsStr.Length > 80) argsStr = argsStr[..77] + "...";

                SetStatus($"\u25cf {toolCall.FunctionName}", Color.Magenta);
                AppendToChat($"\n  \u2590 Tool: {toolCall.FunctionName}\n    {argsStr}\n");

                string result;
                try
                {
                    result = ExecuteTool(toolCall);
                }
                catch (Exception ex)
                {
                    result = JsonSerializer.Serialize(new { error = ex.Message });
                    AppendToChat($"    \u2718 {ex.Message}\n");
                }

                var resultSummary = result.Length > 100 ? result[..97] + "..." : result;
                AppendToChat($"    \u2192 {resultSummary}\n");

                conversation.Add(new ToolChatMessage(toolCall.Id, result));
            }
            continue;
        }

        break;
    }
}

// ── Input Handling ───────────────────────────────────────────────────────────

inputField.Accepting += (_, _) =>
{
    if (isProcessing) return;
    var userInput = inputField.Text;
    if (string.IsNullOrWhiteSpace(userInput)) return;

    inputField.Text = "";
    isProcessing = true;

    SwitchToConversationMode();

    AppendToChat($"\n  \u2590 You\n\n{userInput}\n");
    conversation.Add(new UserChatMessage(userInput));

    _ = Task.Run(async () =>
    {
        try
        {
            await RunAgentLoop();
        }
        catch (Exception ex)
        {
            AppendToChat($"\n  \u26A0 Error: {ex.Message}\n");
        }
        finally
        {
            SetStatus("\u25cb Ready", Color.Green);
            app.Invoke(() =>
            {
                isProcessing = false;
                inputField.SetFocus();
            });
        }
    });
};

// ── Run ──────────────────────────────────────────────────────────────────────

mainWindow.Initialized += (_, _) => inputField.SetFocus();
app.Run(mainWindow);
mainWindow.Dispose();
