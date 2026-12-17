using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DevAICleaner.Desktop.Cleanup;
using DevAICleaner.Desktop.Workflow;

namespace DevAICleaner.Desktop.Tests;

[Collection("Closeout WPF")]
public sealed class ProjectFolderConfirmationOrderTests
{
    private const string OrderedPathId = "ProjectFolderOrderedPath";
    private const string LatinPath = @"D:\fixture\ab\cd\obj";
    private const string HebrewPath = "D:\\fixture\\\u05D0\u05D1\\\u05D2\u05D3\\obj";
    private const string RecycleNotice = "La acción incluye toda la carpeta. Si otro programa agrega archivos " +
        "después de la última comprobación, Windows también puede moverlos a la Papelera.";
    private const string RecycleGitNotice = "Se comprueban el índice y HEAD del repositorio conocido; no se puede descartar " +
        "un repositorio superpuesto que no sea detectable.";
    private const string PairNotice = " Si un traslado falla, se detendrá la solicitud sin revertir los anteriores.";
    private const string PermanentNotice = "Se eliminará la carpeta completa, incluidos todos sus archivos y subcarpetas. " +
        "No se puede deshacer.";
    private const string PermanentGitNotice = "Se comprueban el índice y HEAD del repositorio local identificado. No se puede " +
        "descartar que un repositorio externo sin indicios locales incluya archivos de esta carpeta.";
    private static readonly Rect Client = new(0, 0, 340, 280);
    private static readonly string LongPath = @"D:\Proyecto_á\" + new string('W', 220) +
        @"\Revisión_資料\" + new string('M', 190) + @"\obj";

    [Theory]
    [InlineData(true, LatinPath)]
    [InlineData(true, HebrewPath)]
    [InlineData(false, LatinPath)]
    [InlineData(false, HebrewPath)]
    public Task DisplaysAdjacentDirectoryComponentsInVisualPathOrder(bool recycle, string literal) =>
        Inspect(Presentation(recycle, literal), (dialog, root) =>
        {
            var raw = RawPath(dialog);
            Assert.Equal(literal, raw.Text);
            var tokens = PathTokens(literal);
            var ordered = OrderedPath(dialog);
            var parts = ordered is null
                ? MeasureRawTokens(root, raw, tokens)
                : MeasureOrderedTokens(root, ordered, tokens);

            // These are adjacent directory names, not the Latin target suffix.
            AssertPrecedes(tokens, parts, 4, 6);
            for (var index = 1; index < parts.Length; index++)
                AssertPrecedes(tokens, parts, index - 1, index);
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LiteralPathIsReadOnlyAccessibleAndSelectable(bool recycle) =>
        Inspect(Presentation(recycle, LongPath), (dialog, _) =>
        {
            var raw = RawPath(dialog);
            Assert.Equal(LongPath, raw.Text);
            Assert.True(raw.IsReadOnly && raw.Focusable && raw.IsTabStop);
            var peer = new TextBoxAutomationPeer(raw);
            Assert.Contains("ruta exacta", peer.GetName(), StringComparison.OrdinalIgnoreCase);
            var value = Assert.IsAssignableFrom<IValueProvider>(peer.GetPattern(PatternInterface.Value));
            Assert.True(value.IsReadOnly);
            Assert.Equal(LongPath, value.Value);
            var text = Assert.IsAssignableFrom<ITextProvider>(peer.GetPattern(PatternInterface.Text));
            Assert.Equal(LongPath, text.DocumentRange.GetText(-1));
            raw.SelectAll();
            Assert.Equal(LongPath, raw.SelectedText);
            Assert.Single(Descendants(dialog).OfType<Label>(), label => ReferenceEquals(label.Target, raw));
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task LongPathViewportsReachBothEnds(bool recycle) =>
        Inspect(Presentation(recycle, LongPath), async (dialog, root) =>
        {
            var raw = RawPath(dialog);
            AssertVisibleBounds(root, raw, new Rect(raw.RenderSize));
            Assert.Equal(TextWrapping.Wrap, raw.TextWrapping);
            raw.ScrollToHome();
            await Layout(root);
            Assert.Equal(0, raw.GetFirstVisibleLineIndex());
            Assert.InRange(raw.GetLastVisibleLineIndex(), 0, raw.LineCount - 2);
            raw.ScrollToEnd();
            await Layout(root);
            Assert.True(raw.VerticalOffset > 0);
            Assert.Equal(raw.LineCount - 1, raw.GetLastVisibleLineIndex());
            raw.ScrollToHome();
            await Layout(root);
            Assert.Equal(0, raw.GetFirstVisibleLineIndex());
            Assert.Equal(LongPath, raw.Text);

            // On the original dialog the literal box is the sole path viewport.
            // If there is a separate primary view, it too must reach the exact target.
            if (OrderedPath(dialog) is not { } ordered)
                return;
            Assert.True(ordered.Focusable && ordered.IsTabStop);
            var parts = Descendants(ordered).OfType<TextBlock>().ToArray();
            Assert.Equal(PathTokens(LongPath), parts.Select(part => part.Text));
            Assert.True(ordered.ScrollableWidth > 0);
            AssertVisibleBounds(root, parts[0], new Rect(parts[0].RenderSize));
            var leaf = parts[^1];
            var clip = VisualParents(leaf).OfType<ScrollContentPresenter>()
                .First(presenter => ReferenceEquals(presenter.ScrollOwner, ordered));
            var local = new Rect(leaf.RenderSize);
            Assert.True(leaf.TransformToAncestor(clip).TransformBounds(local).Left >= clip.RenderSize.Width);
            ordered.ScrollToRightEnd();
            await Layout(root);
            Assert.Equal(ordered.ScrollableWidth, ordered.HorizontalOffset);
            AssertVisibleBounds(root, leaf, local);
            ordered.ScrollToLeftEnd();
            await Layout(root);
            Assert.Equal(0d, ordered.HorizontalOffset);
            AssertVisibleBounds(root, parts[0], new Rect(parts[0].RenderSize));
        });

    [Theory]
    [InlineData("bin", "obj")]
    [InlineData("obj", "bin")]
    public Task RecyclePairPreservesBothExactTargetsInPresentationOrder(string first, string second)
    {
        const string prefix = @"D:\fixture\ab\cd\";
        string[] targets = [prefix + first, prefix + second];
        var literal = string.Join('\n', targets);
        var review = Presentation(true, literal, pair: true);
        return Inspect(review, (dialog, root) =>
        {
            var heading = Assert.Single(Descendants(dialog).OfType<TextBlock>(), block => block.Text == review.ActionText);
            AssertVisibleBounds(root, heading, new Rect(heading.RenderSize));
            var raw = RawPath(dialog);
            var peer = new TextBoxAutomationPeer(raw);
            var value = Assert.IsAssignableFrom<IValueProvider>(peer.GetPattern(PatternInterface.Value));
            var text = Assert.IsAssignableFrom<ITextProvider>(peer.GetPattern(PatternInterface.Text));
            raw.SelectAll();
            // WPF can represent the row delimiter as CRLF; do not normalize any path component.
            foreach (var exposed in new[] { raw.Text, value.Value, text.DocumentRange.GetText(-1), raw.SelectedText })
                Assert.Equal(targets, exposed.Split(["\r\n", "\n"], StringSplitOptions.None));

            Rect firstLeaf, secondLeaf;
            if (OrderedPath(dialog) is { } ordered)
            {
                var tokens = targets.SelectMany(PathTokens).ToArray();
                var bounds = MeasureOrderedTokens(root, ordered, tokens);
                var secondRow = PathTokens(targets[0]).Length;
                for (var index = 1; index < bounds.Length; index++)
                    if (index != secondRow)
                        AssertPrecedes(tokens, bounds, index - 1, index);
                firstLeaf = bounds[secondRow - 1];
                secondLeaf = bounds[^1];
            }
            else
            {
                firstLeaf = MeasureRawToken(root, raw, targets[0].Length - first.Length, first.Length);
                var secondStart = raw.Text.IndexOf('\n') + 1;
                secondLeaf = MeasureRawToken(root, raw, secondStart + prefix.Length, second.Length);
            }
            Assert.True(firstLeaf.Bottom <= secondLeaf.Top, $"Expected {first} above {second}: {firstLeaf} vs. {secondLeaf}");
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(true, false, "Mover la carpeta a la Papelera", "Mover a la Papelera")]
    [InlineData(true, true, "Mover ambas carpetas a la Papelera", "Mover a la Papelera")]
    [InlineData(false, false, "Eliminar permanentemente la carpeta", "Eliminar permanentemente")]
    public Task KeepsItsMethodNoticesAndCancelAsInitialFocusWithoutAnAffirmativeDefault(
        bool recycle, bool pair, string title, string caption)
    {
        var literal = pair ? @"D:\fixture\bin" + "\n" + @"D:\fixture\obj" : LatinPath;
        var presentation = Presentation(recycle, literal, pair);
        return Inspect(presentation, (dialog, _) =>
        {
            Assert.Equal(title, dialog.Title);
            Assert.Equal(2, Descendants(dialog).OfType<Button>().Count());
            var cancel = Find<Button>(dialog, "ProjectFolderCancel");
            var confirm = Find<Button>(dialog, recycle ? "ProjectFolderConfirmRecycle" : "ProjectFolderConfirmPermanent");
            Assert.Equal("Cancelar", new ButtonAutomationPeer(cancel).GetName());
            Assert.Equal(caption, new ButtonAutomationPeer(confirm).GetName());
            Assert.Same(cancel, FocusManager.GetFocusedElement(dialog));
            Assert.True(cancel.IsCancel && cancel.Focusable && cancel.IsTabStop);
            Assert.False(cancel.IsDefault); // The folder dialog uses focused Cancel, not a Return default.
            Assert.False(confirm.IsDefault);
            Assert.False(confirm.IsCancel);
            Assert.True(confirm.IsEnabled && confirm.Focusable && confirm.IsTabStop);

            var messages = Descendants(dialog).OfType<TextBlock>().Select(block => block.Text).ToArray();
            Assert.Contains(presentation.ActionText, messages);
            Assert.Contains(recycle ? RecycleNotice + (pair ? PairNotice : "") : PermanentNotice, messages);
            Assert.Contains(recycle ? RecycleGitNotice : PermanentGitNotice, messages);
            return Task.CompletedTask;
        });
    }

    private static ProjectFolderConfirmation Presentation(bool recycle, string literal, bool pair = false) => recycle
        ? new(literal, pair ? "Mover ambas carpetas a la Papelera (sin eliminación definitiva)." :
            "Mover a la Papelera (sin eliminación definitiva).", RecycleNotice + (pair ? PairNotice : ""),
            RecycleGitNotice, CleanupAction.Recycle)
        : new(literal, "Eliminar permanentemente", PermanentNotice, PermanentGitNotice, CleanupAction.PermanentDelete);

    private static Task Inspect(ProjectFolderConfirmation presentation, Func<Window, FrameworkElement, Task> inspect) =>
        InspectionPathReviewTests.OnSta(async () =>
        {
            var dialog = new ProjectFolderConfirmationDialog(presentation);
            try
            {
                var root = Assert.IsAssignableFrom<FrameworkElement>(dialog.Content);
                await Layout(root);
                await inspect(dialog, root);
                Assert.Same(presentation, dialog.DataContext);
                Assert.False(dialog.IsVisible);
                Assert.Null(dialog.DialogResult);
            }
            finally { dialog.Close(); }
        });

    private static async Task Layout(FrameworkElement root)
    {
        root.Measure(Client.Size);
        root.Arrange(Client);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        root.UpdateLayout();
    }

    private static string[] PathTokens(string path) => path.Split('\\').SelectMany((part, index) =>
        index == 0 ? new[] { part } : new[] { "\\", part }).ToArray();

    private static Rect[] MeasureRawTokens(FrameworkElement root, TextBox raw, string[] tokens)
    {
        var start = 0;
        var bounds = new Rect[tokens.Length];
        for (var index = 0; index < tokens.Length; index++)
        {
            bounds[index] = MeasureRawToken(root, raw, start, tokens[index].Length);
            start += tokens[index].Length;
        }
        return bounds;
    }

    // Measure rendered character edges on the unchanged dialog so RED is about geometry, not a missing element.
    private static Rect MeasureRawToken(FrameworkElement root, TextBox raw, int start, int count)
    {
        Rect bounds = Rect.Empty;
        for (var index = start; index < start + count; index++)
        {
            var leading = raw.GetRectFromCharacterIndex(index, false);
            var trailing = raw.GetRectFromCharacterIndex(index, true);
            Assert.False(leading.IsEmpty || trailing.IsEmpty, $"No character geometry for {index} in {raw.Text}.");
            bounds.Union(leading);
            bounds.Union(trailing);
        }
        Assert.True(new Rect(raw.RenderSize).Contains(bounds));
        return AssertVisibleBounds(root, raw, bounds);
    }

    private static Rect[] MeasureOrderedTokens(FrameworkElement root, ScrollViewer ordered, string[] tokens)
    {
        var parts = Descendants(ordered).OfType<TextBlock>().ToArray();
        Assert.Equal(tokens, parts.Select(part => part.Text));
        return parts.Select(part => AssertVisibleBounds(root, part, new Rect(part.RenderSize))).ToArray();
    }

    private static void AssertPrecedes(string[] tokens, Rect[] parts, int before, int after)
    {
        var left = parts[before];
        var right = parts[after];
        var scale = Math.Max(left.Right, right.Right);
        var rounding = 4 * (Math.BitIncrement(scale) - scale);
        Assert.True(left.Top < right.Bottom && right.Top < left.Bottom &&
            left.Left + left.Width / 2 < right.Left + right.Width / 2 && left.Right - right.Left <= rounding,
            $"Expected {tokens[before]} left of {tokens[after]} on the same row: {left} vs. {right}");
    }

    private static Rect AssertVisibleBounds(FrameworkElement root, FrameworkElement element, Rect local)
    {
        Assert.True(local.Width > 0 && local.Height > 0);
        var bounds = element.TransformToAncestor(root).TransformBounds(local);
        Assert.True(Client.Contains(bounds), $"{bounds} must fit in {Client}.");
        foreach (var clip in VisualParents(element).OfType<ScrollContentPresenter>())
        {
            var placed = element.TransformToAncestor(clip).TransformBounds(local);
            var visible = new Rect(clip.RenderSize);
            // Only allow roundoff from subtracting the scroll translation, not a pixel of clipping.
            var scale = Math.Max(clip.ExtentWidth, clip.ExtentHeight);
            var rounding = 4 * (Math.BitIncrement(scale) - scale);
            visible.Inflate(rounding, rounding);
            Assert.True(visible.Contains(placed), $"{placed} must fit in the scroll viewport {visible}.");
        }
        return bounds;
    }

    private static IEnumerable<DependencyObject> VisualParents(DependencyObject child)
    {
        for (var parent = VisualTreeHelper.GetParent(child); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            yield return parent;
    }

    private static TextBox RawPath(Window dialog) => Find<TextBox>(dialog, "ProjectFolderConfirmationPath");

    private static ScrollViewer? OrderedPath(Window dialog) => Descendants(dialog).OfType<ScrollViewer>()
        .SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == OrderedPathId);

    private static T Find<T>(DependencyObject root, string id) where T : FrameworkElement =>
        Assert.Single(Descendants(root).OfType<T>(), item => AutomationProperties.GetAutomationId(item) == id);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root) =>
        LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>()
            .SelectMany(child => Descendants(child).Prepend(child));
}
