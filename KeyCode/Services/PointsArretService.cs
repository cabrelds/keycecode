using System.IO;

namespace KeyCode.Services;

/// <summary>
/// Points d'arrêt par fichier (lignes à partir de 1), avec condition optionnelle.
/// Persistés dans SettingsService.PointsArret au format « ligne|chemin » ou « ligne|chemin|condition ».
/// </summary>
public static class PointsArretService
{
    private static readonly Dictionary<string, List<int>> _points = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Dictionary<int, string>> _conditions = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Paramètres : chemin concerné (null = tous) et émetteur du changement (évite les boucles).</summary>
    public static event Action<string?, object?>? PointsChanges;

    static PointsArretService()
    {
        Charger();
    }

    public static string? Normaliser(string? chemin)
    {
        if (string.IsNullOrWhiteSpace(chemin)) return null;
        try { return Path.GetFullPath(chemin); }
        catch (Exception) { return null; }
    }

    public static List<int> Obtenir(string? chemin)
    {
        var c = Normaliser(chemin);
        return c != null && _points.TryGetValue(c, out var liste) ? liste.ToList() : new List<int>();
    }

    public static string? Condition(string? chemin, int ligne)
    {
        var c = Normaliser(chemin);
        return c != null && _conditions.TryGetValue(c, out var conds) && conds.TryGetValue(ligne, out var texte)
            ? texte
            : null;
    }

    public static List<(string Chemin, int Ligne)> ObtenirTous() =>
        _points
            .OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
            .SelectMany(k => k.Value.Select(l => (k.Key, l)))
            .ToList();

    public static int Total => _points.Values.Sum(l => l.Count);

    public static void Definir(string chemin, IEnumerable<int> lignes, object? source = null,
        IDictionary<int, string>? conditions = null)
    {
        var c = Normaliser(chemin);
        if (c == null) return;

        var liste = lignes.Where(l => l > 0).Distinct().OrderBy(l => l).ToList();
        var conds = new Dictionary<int, string>();
        if (conditions != null)
        {
            foreach (var (ligne, texte) in conditions)
            {
                if (liste.Contains(ligne) && !string.IsNullOrWhiteSpace(texte))
                    conds[ligne] = texte.Replace('\r', ' ').Replace('\n', ' ').Trim();
            }
        }

        var anciennes = _points.TryGetValue(c, out var l0) ? l0 : new List<int>();
        var anciennesConds = _conditions.TryGetValue(c, out var c0) ? c0 : new Dictionary<int, string>();
        if (liste.SequenceEqual(anciennes)
            && conds.Count == anciennesConds.Count
            && conds.All(k => anciennesConds.TryGetValue(k.Key, out var v) && v == k.Value))
        {
            return;
        }

        if (liste.Count == 0)
        {
            _points.Remove(c);
            _conditions.Remove(c);
        }
        else
        {
            _points[c] = liste;
            if (conds.Count == 0) _conditions.Remove(c);
            else _conditions[c] = conds;
        }

        Sauver();
        PointsChanges?.Invoke(c, source);
    }

    public static void ToutSupprimer()
    {
        if (_points.Count == 0) return;
        _points.Clear();
        _conditions.Clear();
        Sauver();
        PointsChanges?.Invoke(null, null);
    }

    private static void Charger()
    {
        foreach (var entree in SettingsService.PointsArret ?? new List<string>())
        {
            var i = entree.IndexOf('|');
            if (i <= 0) continue;
            if (!int.TryParse(entree[..i], out var ligne) || ligne < 1) continue;

            var reste = entree[(i + 1)..];
            var cheminBrut = reste;
            string? condition = null;
            var j = reste.IndexOf('|');
            if (j >= 0)
            {
                cheminBrut = reste[..j];
                condition = reste[(j + 1)..];
            }

            var chemin = Normaliser(cheminBrut);
            if (chemin == null) continue;

            if (!_points.TryGetValue(chemin, out var liste))
                _points[chemin] = liste = new List<int>();
            if (!liste.Contains(ligne)) liste.Add(ligne);

            if (!string.IsNullOrWhiteSpace(condition))
            {
                if (!_conditions.TryGetValue(chemin, out var conds))
                    _conditions[chemin] = conds = new Dictionary<int, string>();
                conds[ligne] = condition.Trim();
            }
        }

        foreach (var liste in _points.Values) liste.Sort();
    }

    private static void Sauver()
    {
        SettingsService.PointsArret = _points
            .SelectMany(k => k.Value.Select(l =>
                _conditions.TryGetValue(k.Key, out var conds) && conds.TryGetValue(l, out var condition)
                    ? $"{l}|{k.Key}|{condition}"
                    : $"{l}|{k.Key}"))
            .ToList();
    }
}