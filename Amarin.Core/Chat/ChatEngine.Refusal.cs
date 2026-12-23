namespace Amarin.Core;

internal sealed partial class ChatEngine
{
    /// <summary>
    /// Ответ окончательного отказа: тот же запрос, но вместо его текста и вызовов — «Я, модель,
    /// отказываюсь…». В истории модели остаётся обычный текст, без вызова, который ждал бы ответа.
    /// </summary>
    private static StreamedChatCompletion AsFinalRefusal(StreamedChatCompletion streamed, string modelId, string reasons) =>
        new()
        {
            Text = Refusals.FinalText(modelId, reasons, streamed.Text),
            ThinkingElapsed = streamed.ThinkingElapsed,
            FinishReason = streamed.FinishReason,
            Cost = streamed.Cost,
            PromptTokens = streamed.PromptTokens,
            CompletionTokens = streamed.CompletionTokens,
            TotalTokens = streamed.TotalTokens,
            Model = streamed.Model
        };
}
