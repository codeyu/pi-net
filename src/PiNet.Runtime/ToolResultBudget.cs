// No counterpart in pigo: it limits each tool result (as ToolExecutor does here), but
// not what one reply gets back together. Ten files read side by side can take more
// than the whole context, and no compaction helps then: the last results are always
// kept. Every later request would fail too.

namespace PiNet.Runtime;

internal static class ToolResultBudget
{
    /// <summary>
    /// FitAsync shortens the results of one reply if they would take more than half of
    /// the context window. The short ones stay whole; the long ones share the rest.
    /// This is before the model has seen them: what was sent must not change.
    /// </summary>
    internal static async Task<IReadOnlyList<ToolResultMessage>> FitAsync(
        IReadOnlyList<ToolResultMessage> results, LoopConfig config, CancellationToken cancellationToken)
    {
        var sizes = results.Select(Compaction.Estimate).ToArray();
        if (await Compaction.WindowAsync(config, sizes.Sum(), cancellationToken) is not (> 0 and var window) || sizes.Sum() <= window / 2)
        {
            return results;
        }
        var fitted = results.ToArray();
        var left = window / 2;
        var others = results.Count;
        foreach (var i in Enumerable.Range(0, results.Count).OrderBy(i => sizes[i]))
        {
            var share = left / others--;
            if (sizes[i] > share)
            {
                // By the share, as the estimate counts bytes and a cut counts characters.
                var text = results[i].Content.ContentToText();
                fitted[i] = results[i] with
                {
                    Content = [new TextContent(TextCut.Middle(text, (int)((long)text.Length * share / sizes[i]))), .. results[i].Content.Where(c => c is not TextContent)],
                };
            }
            left -= Math.Min(sizes[i], share);
        }
        return fitted;
    }
}
