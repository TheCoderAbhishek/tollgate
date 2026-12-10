// Smoke test of the official OpenAI SDK for .NET against Tollgate (NFR-12, US-01). A .NET 10 file-based app:
//   dotnet run tests/sdk/dotnet/smoke.cs
// Reads OPENAI_BASE_URL and OPENAI_API_KEY, and TOLLGATE_MODEL (default chat-default). Exit code 0 when every check passes.
#:package OpenAI@2.15.0
#:property ManagePackageVersionsCentrally=false
#:property PublishAot=false

using System.ClientModel;
using OpenAI;
using OpenAI.Chat;

var baseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? throw new InvalidOperationException("Set OPENAI_BASE_URL.");
var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY") ?? throw new InvalidOperationException("Set OPENAI_API_KEY.");
var model = Environment.GetEnvironmentVariable("TOLLGATE_MODEL") ?? "chat-default";

// the only change an application makes: the endpoint and the key
var options = new OpenAIClientOptions { Endpoint = new Uri(baseUrl) };
var openAi = new OpenAIClient(new ApiKeyCredential(key), options);
var chat = openAi.GetChatClient(model);
ChatMessage[] messages = [new SystemChatMessage("Be brief."), new UserChatMessage("Say hello.")];
var failures = 0;

void Check(string name, bool ok, object? detail = null)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} dotnet {name}{(ok ? "" : " - " + detail)}");
    if (!ok) failures++;
}

var result = await chat.CompleteChatAsync(messages);
var completion = result.Value;
Check("non-streaming completion", completion.Content.Count > 0 && completion.Content[0].Text.Length > 0 && completion.Usage.TotalTokenCount > 0, completion.FinishReason);
var response = result.GetRawResponse();
Check("request id header", response.Headers.TryGetValue("x-tollgate-request-id", out var requestId) && requestId!.StartsWith("req_"), requestId);

var text = "";
ChatFinishReason? finish = null;
ChatTokenUsage? usage = null;
await foreach (var update in chat.CompleteChatStreamingAsync(messages))
{
    foreach (var part in update.ContentUpdate) text += part.Text;
    finish ??= update.FinishReason;
    usage ??= update.Usage;
}
Check("streaming completion", text.Length > 0 && finish == ChatFinishReason.Stop, $"{text} / {finish}");
// the .NET SDK asks for usage on every stream (stream_options.include_usage), so the gateway passes it on
Check("usage in the stream", usage is { TotalTokenCount: > 0 }, usage);

var models = (await openAi.GetOpenAIModelClient().GetModelsAsync()).Value.Select(m => m.Id).ToList();
Check("model list", models.Contains(model), string.Join(", ", models));

try
{
    await openAi.GetChatClient("not-an-allowed-alias").CompleteChatAsync(messages);
    Check("error contract", false, "no error raised");
}
catch (ClientResultException e)
{
    Check("error contract", e.Status == 403 && e.Message.Contains("model_not_allowed"), e.Message);
}

return failures == 0 ? 0 : 1;
