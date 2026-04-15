// =============================================================================
// Coding Agent in C# — A port of "The Emperor Has No Clothes" by Mihail Eric
// ~200 lines. 3 tools. 1 loop. Any OpenAI-compatible provider via OpenRouter.
// =============================================================================

using System.ClientModel;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using OpenAI.Chat;

// ── Configuration (from appsettings.json) ────────────────────────────────────

var config = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: false)
    .AddJsonFile("appsettings.Local.json", optional: true)  // Local overrides (not committed)
    .Build();

var apiKey = config["LLM:ApiKey"]
    ?? throw new InvalidOperationException("Set LLM:ApiKey in appsettings.json");

var model = config["LLM:Model"] ?? "anthropic/claude-sonnet-4-20250514";
Console.WriteLine($"DEBUG: Model loaded from config = {model}");
var baseUrl = config["LLM:BaseUrl"] ?? "https://openrouter.ai/api/v1";

var credential = new ApiKeyCredential(apiKey);
var options = new OpenAI.OpenAIClientOptions { Endpoint = new Uri(baseUrl) };
var client = new OpenAI.OpenAIClient(credential, options);
var chatClient = client.GetChatClient(model);

// ── Terminal Colors ──────────────────────────────────────────────────────────

const string YouColor = "\u001b[94m";
const string AssistantColor = "\u001b[93m";
const string ToolColor = "\u001b[90m";
const string ResetColor = "\u001b[0m";

// ── Path Helper ──────────────────────────────────────────────────────────────

static string ResolveAbsPath(string path)
{
    // file.py -> C:\Users\you\project\file.py
    if (Path.IsPathRooted(path))
        return Path.GetFullPath(path);
    return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), path));
}

// ── Tool 1: Read File ────────────────────────────────────────────────────────

static string ReadFileTool(string filename)
{
    var fullPath = ResolveAbsPath(filename);
    var content = File.ReadAllText(fullPath);
    return JsonSerializer.Serialize(new { file_path = fullPath, content });
}

// ── Tool 2: List Files ───────────────────────────────────────────────────────

static string ListFilesTool(string path)
{
    var fullPath = ResolveAbsPath(path);
    var entries = Directory.GetFileSystemEntries(fullPath)
        .Select(e => new
        {
            filename = Path.GetFileName(e),
            type = Directory.Exists(e) ? "dir" : "file"
        })
        .ToArray();
    return JsonSerializer.Serialize(new { path = fullPath, files = entries });
}

// ── Tool 3: Edit File ────────────────────────────────────────────────────────

static string EditFileTool(string path, string oldStr, string newStr)
{
    var fullPath = ResolveAbsPath(path);

    // Empty old_str means create/overwrite the file
    if (string.IsNullOrEmpty(oldStr))
    {
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(fullPath, newStr);
        return JsonSerializer.Serialize(new { path = fullPath, action = "created_file" });
    }

    // Otherwise find-and-replace first occurrence
    var original = File.ReadAllText(fullPath);
    var index = original.IndexOf(oldStr, StringComparison.Ordinal);
    if (index == -1)
        return JsonSerializer.Serialize(new { path = fullPath, action = "old_str not found" });

    var edited = original[..index] + newStr + original[(index + oldStr.Length)..];
    File.WriteAllText(fullPath, edited);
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
            "filename": {
                "type": "string",
                "description": "The path to the file to read."
            }
        },
        "required": ["filename"]
    }
    """)
);

ChatTool listFilesDef = ChatTool.CreateFunctionTool(
    functionName: "list_files",
    functionDescription: "Lists all files and directories at a given path. Use this to navigate the project structure.",
    functionParameters: BinaryData.FromString("""
    {
        "type": "object",
        "properties": {
            "path": {
                "type": "string",
                "description": "The directory path to list files from."
            }
        },
        "required": ["path"]
    }
    """)
);

ChatTool editFileDef = ChatTool.CreateFunctionTool(
    functionName: "edit_file",
    functionDescription: "Edits a file by replacing the first occurrence of old_str with new_str. If old_str is empty, creates or overwrites the file with new_str.",
    functionParameters: BinaryData.FromString("""
    {
        "type": "object",
        "properties": {
            "path": {
                "type": "string",
                "description": "The path to the file to edit or create."
            },
            "old_str": {
                "type": "string",
                "description": "The string to find and replace. Empty string means create/overwrite the file."
            },
            "new_str": {
                "type": "string",
                "description": "The replacement string, or full file content if old_str is empty."
            }
        },
        "required": ["path", "old_str", "new_str"]
    }
    """)
);

ChatTool[] tools = [readFileDef, listFilesDef, editFileDef];

// ── Tool Executor ────────────────────────────────────────────────────────────

static string ExecuteTool(ChatToolCall toolCall)
{
    var args = JsonDocument.Parse(toolCall.FunctionArguments).RootElement;

    return toolCall.FunctionName switch
    {
        "read_file" => ReadFileTool(
            args.GetProperty("filename").GetString()!),

        "list_files" => ListFilesTool(
            args.GetProperty("path").GetString()!),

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

// ── Agent Loop ───────────────────────────────────────────────────────────────

Console.WriteLine($"{AssistantColor}Coding Agent{ResetColor} (model: {model}) - Streaming enabled");
Console.WriteLine($"Working directory: {Directory.GetCurrentDirectory()}");
Console.WriteLine("Type your request. Press Ctrl+C to exit.\n");

List<ChatMessage> conversation = [new SystemChatMessage(SystemPrompt)];

while (true)
{
    // ── Outer loop: get user input ───────────────────────────────────────
    Console.Write($"{YouColor}You:{ResetColor} ");
    var userInput = Console.ReadLine();
    if (userInput is null) break; // Ctrl+C / EOF
    if (string.IsNullOrWhiteSpace(userInput)) continue;

    conversation.Add(new UserChatMessage(userInput));

    // ── Inner loop: call LLM, execute tools until done ───────────────────
    while (true)
    {
        // Stream the response for real-time text output
        var stream = chatClient.CompleteChatStreamingAsync(
            conversation,
            new ChatCompletionOptions
            {
                Tools = { readFileDef, listFilesDef, editFileDef }
            }
        );

        var streamedContent = new StringBuilder();
        // Tool calls arrive in pieces across chunks — accumulate by index
        var toolCallIdsByIndex = new Dictionary<int, string>();
        var toolCallNamesByIndex = new Dictionary<int, StringBuilder>();
        var toolCallArgsByIndex = new Dictionary<int, StringBuilder>();
        ChatFinishReason? finishReason = null;
        bool headerPrinted = false;

        await foreach (var update in stream)
        {
            // Capture finish reason
            if (update.FinishReason.HasValue)
                finishReason = update.FinishReason;

            // Accumulate tool call fragments
            foreach (var tcUpdate in update.ToolCallUpdates)
            {
                var idx = tcUpdate.Index;

                if (tcUpdate.ToolCallId is not null)
                    toolCallIdsByIndex[idx] = tcUpdate.ToolCallId;

                if (tcUpdate.FunctionName is not null)
                {
                    if (!toolCallNamesByIndex.ContainsKey(idx))
                        toolCallNamesByIndex[idx] = new StringBuilder();
                    toolCallNamesByIndex[idx].Append(tcUpdate.FunctionName);
                }

                if (tcUpdate.FunctionArgumentsUpdate is not null)
                {
                    if (!toolCallArgsByIndex.ContainsKey(idx))
                        toolCallArgsByIndex[idx] = new StringBuilder();
                    toolCallArgsByIndex[idx].Append(tcUpdate.FunctionArgumentsUpdate);
                }
            }

            // Stream text content to console in real-time
            foreach (var contentPart in update.ContentUpdate)
            {
                if (contentPart.Kind == ChatMessageContentPartKind.Text)
                {
                    if (!headerPrinted)
                    {
                        Console.Write($"\n{AssistantColor}Assistant:{ResetColor} ");
                        headerPrinted = true;
                    }
                    Console.Write(contentPart.Text);
                    streamedContent.Append(contentPart.Text);
                }
            }
        }

        if (headerPrinted)
            Console.WriteLine("\n");

        // Reassemble complete ChatToolCall objects from accumulated fragments
        var toolCalls = toolCallIdsByIndex.Keys
            .OrderBy(i => i)
            .Select(i => ChatToolCall.CreateFunctionToolCall(
                toolCallIdsByIndex[i],
                toolCallNamesByIndex.GetValueOrDefault(i)?.ToString() ?? "",
                BinaryData.FromString(toolCallArgsByIndex.GetValueOrDefault(i)?.ToString() ?? "{}")
            ))
            .ToList();

        // Build the assistant message for conversation history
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

        // If the LLM wants to call tools
        if (finishReason == ChatFinishReason.ToolCalls && toolCalls.Count > 0)
        {
            foreach (var toolCall in toolCalls)
            {
                Console.WriteLine($"{ToolColor}  [{toolCall.FunctionName}] {toolCall.FunctionArguments}{ResetColor}");

                string result;
                try
                {
                    result = ExecuteTool(toolCall);
                }
                catch (Exception ex)
                {
                    result = JsonSerializer.Serialize(new { error = ex.Message });
                }

                conversation.Add(new ToolChatMessage(toolCall.Id, result));
            }
            // Loop back to call the LLM again with tool results
            continue;
        }

        // Otherwise the LLM is done
        break;
    }
}
