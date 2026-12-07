using System.IO;
using System.Text;
using System.Text.Json;

namespace KeyCode.Services;

/// <summary>
/// Opérations sur le disque demandées par l'agent IA (créer / écrire / supprimer).
/// Tous les chemins sont relatifs au dossier ouvert (Contexte.DossierRacine) et ne peuvent jamais en sortir.
/// </summary>
public static class AgentFichiersService
{
    public enum TypeAction { CreerDossier, EcrireFichier, SupprimerFichier, SupprimerDossier }

    public sealed record ActionAgent(TypeAction Type, string Chemin, string? Contenu);
    public sealed record ResultatAction(ActionAgent Action, bool Succes, string Message);

    private const int MaxActions = 200;
    private const int MaxContenu = 1_000_000;

    private static readonly string[] FichiersProteges = { "Contexte.cs" };
    private static readonly string[] DossiersProteges = { ".git" };

    /// <summary>Lit le JSON produit par Gemini. Retourne null (avec le message d'erreur) s'il est invalide.</summary>
    public static List<ActionAgent>? Analyser(string json, out string erreur)
    {
        erreur = "";
        try
        {
            var options = new JsonDocumentOptions { AllowTrailingCommas = true };
            using var doc = JsonDocument.Parse(json.Trim(), options);

            if (!doc.RootElement.TryGetProperty("actions", out var tableau) || tableau.ValueKind != JsonValueKind.Array)
            {
                erreur = "la propriété « actions » est absente.";
                return null;
            }

            if (tableau.GetArrayLength() > MaxActions)
            {
                erreur = $"trop d'actions (maximum {MaxActions}).";
                return null;
            }

            var liste = new List<ActionAgent>();
            foreach (var el in tableau.EnumerateArray())
            {
                var type = el.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
                var chemin = el.TryGetProperty("chemin", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                var contenu = el.TryGetProperty("contenu", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;

                if (string.IsNullOrWhiteSpace(chemin))
                {
                    erreur = "une action n'a pas de chemin.";
                    return null;
                }

                TypeAction? ta = type?.Trim().ToLowerInvariant() switch
                {
                    "creer_dossier" => TypeAction.CreerDossier,
                    "ecrire_fichier" => TypeAction.EcrireFichier,
                    "supprimer_fichier" => TypeAction.SupprimerFichier,
                    "supprimer_dossier" => TypeAction.SupprimerDossier,
                    _ => null
                };

                if (ta == null)
                {
                    erreur = $"type d'action inconnu : « {type} ».";
                    return null;
                }

                var normalise = chemin.Trim().Replace('/', Path.DirectorySeparatorChar);
                liste.Add(new ActionAgent(ta.Value, normalise, contenu));
            }

            return liste;
        }
        catch (JsonException ex)
        {
            erreur = "JSON invalide (" + ex.Message + ")";
            return null;
        }
    }

    /// <summary>Retourne null si l'action est autorisée, sinon la raison du refus. 'complet' = chemin absolu résolu.</summary>
    public static string? Verifier(string? racine, ActionAgent action, out string complet)
    {
        complet = "";
        if (string.IsNullOrWhiteSpace(racine) || !Directory.Exists(racine))
            return "aucun dossier ouvert";

        if (Path.IsPathRooted(action.Chemin))
            return "chemin absolu interdit";

        if (action.Chemin.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            return "caractères interdits dans le chemin";

        string racineComplete, full;
        try
        {
            racineComplete = Path.GetFullPath(racine).TrimEnd(Path.DirectorySeparatorChar);
            full = Path.GetFullPath(Path.Combine(racineComplete, action.Chemin)).TrimEnd(Path.DirectorySeparatorChar);
        }
        catch (Exception)
        {
            return "chemin invalide";
        }

        if (!full.StartsWith(racineComplete + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "hors du dossier ouvert";

        var relatif = full[(racineComplete.Length + 1)..];
        var segments = relatif.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => DossiersProteges.Contains(s, StringComparer.OrdinalIgnoreCase)))
            return "dossier protégé (.git)";

        var nom = Path.GetFileName(full);
        var ecritureOuSuppression = action.Type != TypeAction.CreerDossier;
        if (ecritureOuSuppression && FichiersProteges.Contains(nom, StringComparer.OrdinalIgnoreCase))
            return "fichier protégé";

        switch (action.Type)
        {
            case TypeAction.CreerDossier:
                if (File.Exists(full)) return "un fichier porte déjà ce nom";
                break;
            case TypeAction.EcrireFichier:
                if (Directory.Exists(full)) return "un dossier porte déjà ce nom";
                if ((action.Contenu?.Length ?? 0) > MaxContenu) return "contenu trop volumineux";
                break;
            case TypeAction.SupprimerFichier:
                if (!File.Exists(full)) return "fichier introuvable";
                if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) return "lien symbolique refusé";
                break;
            case TypeAction.SupprimerDossier:
                if (!Directory.Exists(full)) return "dossier introuvable";
                if (File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint)) return "lien symbolique refusé";
                break;
        }

        complet = full;
        return null;
    }

    /// <summary>Applique les actions (chacune est revérifiée). Prévient l'application une fois à la fin.</summary>
    public static List<ResultatAction> Executer(string racine, IEnumerable<ActionAgent> actions)
    {
        var resultats = new List<ResultatAction>();
        var modifie = false;

        foreach (var a in actions)
        {
            var refus = Verifier(racine, a, out var complet);
            if (refus != null)
            {
                resultats.Add(new ResultatAction(a, false, $"{a.Chemin} : {refus}"));
                continue;
            }

            try
            {
                switch (a.Type)
                {
                    case TypeAction.CreerDossier:
                        Directory.CreateDirectory(complet);
                        break;

                    case TypeAction.EcrireFichier:
                        Directory.CreateDirectory(Path.GetDirectoryName(complet)!);
                        File.WriteAllText(complet, a.Contenu ?? "", new UTF8Encoding(false));
                        break;

                    case TypeAction.SupprimerFichier:
                        File.Delete(complet);
                        AppEvents.SignalerFichierSupprime(complet);
                        break;

                    case TypeAction.SupprimerDossier:
                        var fichiers = Directory.EnumerateFiles(complet, "*", SearchOption.AllDirectories).ToList();
                        Directory.Delete(complet, true);
                        foreach (var f in fichiers) AppEvents.SignalerFichierSupprime(f);
                        break;
                }

                modifie = true;
                resultats.Add(new ResultatAction(a, true, a.Chemin));
            }
            catch (Exception ex)
            {
                resultats.Add(new ResultatAction(a, false, $"{a.Chemin} : {ex.Message}"));
            }
        }

        if (modifie) AppEvents.SignalerDossierModifieParIA();
        return resultats;
    }
}