using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using DevAICleaner.Core;
using DevAICleaner.Core.RuleEditing;

namespace DevAICleaner.Desktop.RuleEditor;

internal abstract class RuleEditorBinding : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Notify([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new(name));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        Notify(name);
        return true;
    }
}

internal sealed class RuleDraft : RuleEditorBinding
{
    private readonly DetectionRule? original;

    public RuleDraft(DetectionRule? original = null)
    {
        this.original = original;
        var definition = original?.Definition;
        Mode = definition?.Mode ?? CleanMode.General;
        Kind = definition?.Kind ?? RuleMatchKind.DirectoryRoot;
        Category = definition?.Category ?? "";
        Target = definition?.Target ?? "";
        AgeHours = Number(definition?.MinAgeHoursExclusive ?? 0);
        Depth = Number(definition?.MaxDepth ?? DetectionRule.MaxSearchDepth);
        Enabled = original?.Enabled ?? true;
    }

    public CleanMode? Mode { get; set => Edit(ref field, value); }
    public RuleMatchKind? Kind { get; set => Edit(ref field, value); }
    public string Category { get; set => Edit(ref field, value); }
    public string Target { get; set => Edit(ref field, value); }
    public string AgeHours { get; set => Edit(ref field, value); }
    public string Depth { get; set => Edit(ref field, value); }
    public bool Enabled { get; set => Edit(ref field, value); }
    public bool IsDirectoryRoot => Kind == RuleMatchKind.DirectoryRoot;
    internal event Action? Changed;

    public string Summary => $"{(Enabled ? "Habilitada" : "Deshabilitada")} · {KindName(Kind)} · "
        + (string.IsNullOrWhiteSpace(Target) ? "(sin ruta, nombre o patrón)" : Target);

    public string PatternHint => Kind switch
    {
        RuleMatchKind.DirectoryRoot => @"Ruta absoluta de carpeta local, por ejemplo C:\Ejemplo. No se admiten raíces de unidad.",
        RuleMatchKind.DirectoryName => "Un nombre exacto de carpeta, sin separadores ni comodines.",
        RuleMatchKind.FileNamePattern => "Un nombre de archivo sin separadores. Se admite un solo * (cero o más caracteres), no * solo ni ?.",
        _ => "Seleccione un tipo de coincidencia."
    };

    public string ScopeHint => HasOriginalDefinition() ? original!.Scope switch
    {
        RuleScope.DirectParentProjectMarker => "De fábrica: requiere un marcador de proyecto en la carpeta superior inmediata.",
        RuleScope.CurrentUserLocalTemp => "De fábrica: solo en la carpeta temporal local del usuario.",
        _ => "Solo dentro del alcance elegido para la búsqueda."
    } : "Solo dentro del alcance elegido para la búsqueda.";

    internal RuleDraft Duplicate() => new()
    {
        Mode = Mode, Kind = Kind, Category = Category, Target = Target,
        AgeHours = AgeHours, Depth = Depth, Enabled = Enabled
    };

    internal DetectionRule Build()
    {
        if (Mode is not { } mode)
            throw new ArgumentException(FieldError(nameof(RuleDefinition.Mode)), nameof(RuleDefinition.Mode));
        if (Kind is not { } kind)
            throw new ArgumentException(FieldError(nameof(RuleDefinition.Kind)), nameof(RuleDefinition.Kind));
        if (!TryNumber(AgeHours, DetectionRule.MaxAgeHours, out var age))
            throw new ArgumentException(FieldError(nameof(RuleDefinition.MinAgeHoursExclusive)), nameof(RuleDefinition.MinAgeHoursExclusive));
        if (!TryNumber(Depth, DetectionRule.MaxSearchDepth, out var depth))
            throw new ArgumentException(FieldError(nameof(RuleDefinition.MaxDepth)), nameof(RuleDefinition.MaxDepth));
        var definition = new RuleDefinition(mode, kind, Category, Target, age, depth);
        return (original?.Edit(definition) ?? DetectionRule.Create(definition)).WithEnabled(Enabled);
    }

    internal string FieldError(string? parameter) => parameter switch
    {
        nameof(RuleDefinition.Mode) => "Seleccione un modo de búsqueda.",
        nameof(RuleDefinition.Kind) => "Seleccione un tipo de coincidencia.",
        nameof(RuleDefinition.Category) =>
            $"Indique una categoría de hasta {DetectionRule.MaxCategoryLength} caracteres ASCII. "
            + "Debe comenzar con una letra o un número; también se admiten puntos, guiones y guiones bajos.",
        nameof(RuleDefinition.MinAgeHoursExclusive) => $"Indique una antigüedad entera de 0 a {DetectionRule.MaxAgeHours} horas.",
        nameof(RuleDefinition.MaxDepth) => $"Indique una profundidad entera de 0 a {DetectionRule.MaxSearchDepth}.",
        nameof(RuleDefinition.Target) when Kind == RuleMatchKind.FileNamePattern =>
            $"Indique un patrón válido de hasta {DetectionRule.MaxPatternLength} caracteres. {PatternHint}",
        nameof(RuleDefinition.Target) => $"Indique una ruta o un nombre válido. {PatternHint}",
        _ => "No se pudo validar la regla."
    };

    internal static string KindName(RuleMatchKind? kind) => kind switch
    {
        RuleMatchKind.DirectoryRoot => "Ruta de carpeta",
        RuleMatchKind.DirectoryName => "Nombre exacto de carpeta",
        RuleMatchKind.FileNamePattern => "Patrón de archivo",
        _ => "Sin tipo"
    };

    internal static bool TryNumber(string text, int maximum, out int value) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
        && value >= 0 && value <= maximum;

    private static string Number(int number) => number.ToString(CultureInfo.InvariantCulture);

    private bool HasOriginalDefinition() => original?.Definition is { } definition
        && Mode == definition.Mode && Kind == definition.Kind && Category == definition.Category && Target == definition.Target
        && TryNumber(AgeHours, DetectionRule.MaxAgeHours, out var age) && age == definition.MinAgeHoursExclusive
        && TryNumber(Depth, DetectionRule.MaxSearchDepth, out var depth) && depth == definition.MaxDepth;

    private void Edit<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (!Set(ref field, value, name))
            return;
        Notify(nameof(Summary));
        Notify(nameof(IsDirectoryRoot));
        Notify(nameof(PatternHint));
        Notify(nameof(ScopeHint));
        Changed?.Invoke();
    }
}
