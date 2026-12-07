using System.IO;
using System.Text.Json;

namespace KeyCode.Services;

/// <summary>
/// Lecture de .vscode/launch.json (commentaires et virgules finales tolérés).
/// Clés prises en charge : name, program, args, python. Variables : ${file}, ${workspaceFolder}, ${fileDirname}, ${fileBasename}.
/// </summary>
public static class LaunchJsonService
{
    public sealed record Configuration(string Nom, string Programme, string Arguments, string Python);

    /// <summary>Nom de la configuration choisie dans le panneau (en mémoire).</summary>
    public static string? NomActif { get; set; }

    public static List<Configuration> Lire(string? racine, string? fichierActif, out string? erreur)
    {
        erreur = null;
        var liste = new List<Configuration>();
        if (string.IsNullOrWhiteSpace(racine)) return liste;

        var chemin = Path.Combine(racine, ".vscode", "launch.json");
        if (!File.Exists(chemin)) return liste;

        try
        {
            var options = new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            };
            using var doc = JsonDocument.Parse(File.ReadAllText(chemin), options);

            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("configurations", out var tableau)
                || tableau.ValueKind != JsonValueKind.Array)
            {
                erreur = "la propriété « configurations » est absente.";
                return liste;
            }

            foreach (var c in tableau.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object) continue;
                if (Chaine(c, "request") is { } requete
                    && requete.Equals("attach", StringComparison.OrdinalIgnoreCase))
                    continue;

                var nom = Chaine(c, "name") ?? "Sans nom";
                var programme = Substituer(Chaine(c, "program") ?? "${file}", racine, fichierActif);
                if (!programme.Contains("${", StringComparison.Ordinal) && !Path.IsPathRooted(programme))
                    programme = Path.GetFullPath(Path.Combine(racine, programme));

                var python = Substituer(Chaine(c, "python") ?? "python", racine, fichierActif);
                liste.Add(new Configuration(nom, programme, Arguments(c, racine, fichierActif), python));
            }
        }
        catch (Exception ex)
        {
            erreur = ex.Message;
        }

        return liste;
    }

    /// <summary>Configuration choisie (ou la première). Null s'il n'y a pas de launch.json exploitable.</summary>
    public static Configuration? ConfigurationActive(string? racine, string? fichierActif, out string? erreur)
    {
        var liste = Lire(racine, fichierActif, out erreur);
        if (liste.Count == 0) return null;
        return liste.FirstOrDefault(c => c.Nom == NomActif) ?? liste[0];
    }

    private static string? Chaine(JsonElement e, string nom) =>
        e.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Arguments(JsonElement c, string racine, string? fichier)
    {
        if (!c.TryGetProperty("args", out var args)) return "";
        if (args.ValueKind == JsonValueKind.String)
            return Substituer(args.GetString() ?? "", racine, fichier);
        if (args.ValueKind != JsonValueKind.Array) return "";

        var morceaux = new List<string>();
        foreach (var a in args.EnumerateArray())
        {
            var texte = Substituer(a.ValueKind == JsonValueKind.String ? a.GetString() ?? "" : a.ToString(), racine, fichier);
            morceaux.Add(texte.Length == 0 || texte.Contains(' ') || texte.Contains('"')
                ? "\"" + texte.Replace("\"", "\\\"") + "\""
                : texte);
        }
        return string.Join(" ", morceaux);
    }

    private static string Substituer(string texte, string racine, string? fichier)
    {
        var s = texte.Replace("${workspaceFolder}", racine);
        if (fichier != null)
        {
            s = s.Replace("${file}", fichier)
                 .Replace("${fileDirname}", Path.GetDirectoryName(fichier) ?? "")
                 .Replace("${fileBasename}", Path.GetFileName(fichier));
        }
        return s;
    }
}