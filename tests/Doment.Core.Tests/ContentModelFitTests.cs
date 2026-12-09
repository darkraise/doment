using System.Globalization;
using System.Text;
using Doment.Core.TestStream;

namespace Doment.Core.Tests;

/// <summary>
/// The content-model fitter (media sources spec, section 5): computes each state's quantiles, dwell and transitions
/// from a labelled trace, and checks that the committed <see cref="ContentModels"/> data is that fit.
/// </summary>
public sealed class ContentModelFitTests
{
    [Theory]
    [InlineData("desktop")]
    [InlineData("game")]
    public void a6_models_match_fit(string content)
    {
        ContentModelData fitted = Fit(content, Committed(content));
        ContentModelData committed = content == "desktop" ? ContentModels.Desktop : ContentModels.Game;

        Assert.True(
            Initializer(committed) == Initializer(fitted),
            $"ContentModels data for {content} differs from the fit of its committed trace; the data that matches:"
                + Environment.NewLine
                + Initializer(fitted)
        );
    }

    internal static Trace Committed(string content)
    {
        string path = Path.Combine(MediaSourcesAcceptance.RepositoryRoot(), "tools", "media-traces", $"{content}-1440p120.trace");
        TraceResult read = TraceReader.Read(path);
        return read.Trace ?? throw new InvalidOperationException(read.Rejection?.Message(path));
    }

    internal static ContentModelData Fit(string name, Trace trace)
    {
        string[] labels = trace.Segments ?? throw new ArgumentException("the trace has no segment labels", nameof(trace));
        string[] order = [.. labels.Distinct()];
        int n = labels.Length;
        double budget = trace.BudgetBytes;

        var states = new ContentState[order.Length];
        for (int s = 0; s < order.Length; s++)
        {
            string label = order[s];
            double[] relative =
            [
                .. Enumerable
                    .Range(0, n)
                    .Where(i => labels[i] == label && !trace.Key[i])
                    .Select(i => trace.Sizes[i] / budget)
                    .Order(),
            ];
            if (relative.Length == 0)
            {
                throw new ArgumentException($"label {label} has no d frames", nameof(trace));
            }

            int frames = labels.Count(l => l == label);
            int runs = Enumerable.Range(0, n).Count(i => labels[i] == label && (i == 0 || labels[i - 1] != label));

            var transitions = new double[order.Length];
            int exits = 0;
            for (int i = 0; i < n; i++)
            {
                string next = labels[(i + 1) % n];
                if (labels[i] == label && next != label)
                {
                    transitions[Array.IndexOf(order, next)]++;
                    exits++;
                }
            }
            for (int t = 0; t < transitions.Length; t++)
            {
                transitions[t] /= exits;
            }

            states[s] = new ContentState(
                label,
                [.. ContentModel.QuantileLevels.Select(p => Quantile(relative, p))],
                (double)frames / runs,
                transitions
            );
        }

        double keyRelative = Enumerable.Range(0, n).Where(i => trace.Key[i]).Average(i => trace.Sizes[i]) / budget;
        return new ContentModelData(name, states, keyRelative);
    }

    /// <summary>The <paramref name="p"/> quantile of sorted values, interpolated linearly between order statistics.</summary>
    internal static double Quantile(IReadOnlyList<double> sorted, double p)
    {
        double h = (sorted.Count - 1) * p;
        int low = (int)Math.Floor(h);
        return low + 1 >= sorted.Count ? sorted[^1] : sorted[low] + (h - low) * (sorted[low + 1] - sorted[low]);
    }

    // The data as the C# initializer of ContentModels, every number to 6 significant digits, so two models print
    // alike exactly when they agree to 6 significant digits.
    private static string Initializer(ContentModelData data)
    {
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"new(\n    \"{data.Name}\",\n    [\n");
        foreach (ContentState state in data.States)
        {
            text.Append(
                CultureInfo.InvariantCulture,
                $"        new(\"{state.Label}\", [{List(state.Quantiles)}], {Number(state.MeanDwell)}, [{List(state.Transitions)}]),\n"
            );
        }
        text.Append(CultureInfo.InvariantCulture, $"    ],\n    {Number(data.KeyRelative)}\n);");
        return text.ToString();
    }

    private static string List(double[] values) => string.Join(", ", values.Select(Number));

    private static string Number(double value) => value.ToString("G6", CultureInfo.InvariantCulture);
}
