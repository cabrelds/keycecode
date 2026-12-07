using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;

namespace KeyCode.Services;

/// <summary>
/// Client du protocole DAP (Debug Adapter Protocol) vers debugpy (Python).
/// Tous les événements publics sont déclenchés sur le thread de l'interface.
/// </summary>
public static class DebogageService
{
    public enum Etat { Arrete, Demarrage, Execution, EnPause }

    public static Etat EtatActuel { get; private set; } = Etat.Arrete;
    public static bool EnSession => EtatActuel != Etat.Arrete;

    /// <summary>Fichier et ligne (à partir de 1) où le programme est en pause, sinon null.</summary>
    public static (string Chemin, int Ligne)? PositionPause { get; private set; }

    public sealed record CadrePile(int Id, string Nom, string? Chemin, int Ligne);
    public sealed record Portee(string Nom, int Reference);
    public sealed record VarInfo(string Nom, string Valeur, string? Type, int Reference);

    /// <summary>Pile d'appels du thread en pause (cadre 0 = le plus récent).</summary>
    public static IReadOnlyList<CadrePile> Pile { get; private set; } = new List<CadrePile>();

    /// <summary>Indice du cadre choisi dans le panneau (utilisé pour les variables et le survol).</summary>
    public static int CadreActif { get; set; }

    public static event Action? EtatChange;
    public static event Action? PauseChange;

    private static readonly Dictionary<int, TaskCompletionSource<JsonElement>> _attentes = new();
    private static readonly HashSet<string> _fichiersPoints = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim _verrouEcriture = new(1, 1);

    private static TcpClient? _client;
    private static NetworkStream? _flux;
    private static CancellationTokenSource? _cts;
    private static TaskCompletionSource<bool>? _initialise;
    private static int _seq;
    private static int _session;
    private static int? _threadId;

    static DebogageService()
    {
        PointsArretService.PointsChanges += (chemin, _) =>
        {
            if (EtatActuel is Etat.Arrete or Etat.Demarrage || _cts == null) return;
            _ = EnvoyerPointsSecuriseAsync(chemin);
        };
    }

    public static int PortLibre()
    {
        var ecouteur = new TcpListener(IPAddress.Loopback, 0);
        ecouteur.Start();
        var port = ((IPEndPoint)ecouteur.LocalEndpoint).Port;
        ecouteur.Stop();
        return port;
    }

    // ------------------------------------------------------------------
    // Cycle de vie
    // ------------------------------------------------------------------

    /// <summary>Se connecte à debugpy (déjà lancé avec --listen) et configure la session.</summary>
    public static async Task DemarrerAsync(string programme, int port)
    {
        Terminer();
        var session = ++_session;
        var cts = new CancellationTokenSource();
        _cts = cts;
        var jeton = cts.Token;
        ChangerEtat(Etat.Demarrage);

        try
        {
            var limite = DateTime.UtcNow.AddSeconds(40);
            TcpClient? client = null;
            while (client == null)
            {
                jeton.ThrowIfCancellationRequested();
                var essai = new TcpClient();
                try
                {
                    await essai.ConnectAsync(IPAddress.Loopback, port, jeton);
                    client = essai;
                }
                catch (SocketException) when (DateTime.UtcNow < limite)
                {
                    essai.Dispose();
                    await Task.Delay(300, jeton);
                }
            }

            if (session != _session)
            {
                client.Dispose();
                return;
            }

            _client = client;
            var flux = client.GetStream();
            _flux = flux;
            _initialise = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = Task.Run(() => BoucleLectureAsync(flux, session, jeton));

            await RequeteAsync("initialize", new
            {
                clientID = "keycode",
                clientName = "KeyceCode",
                adapterID = "python",
                pathFormat = "path",
                linesStartAt1 = true,
                columnsStartAt1 = true,
                supportsVariableType = true
            }, jeton);

            // La réponse à « attach » n'arrive qu'après configurationDone : on ne l'attend pas ici
            _ = RequeteAsync("attach", new { justMyCode = true }, jeton);

            await _initialise.Task.WaitAsync(TimeSpan.FromSeconds(30), jeton);

            foreach (var chemin in PointsArretService.ObtenirTous()
                         .Select(t => t.Chemin).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                await EnvoyerPointsAsync(chemin, jeton);
            }

            await RequeteAsync("setExceptionBreakpoints", new { filters = new[] { "uncaught" } }, jeton);
            await RequeteAsync("configurationDone", new { }, jeton);

            if (session == _session && EtatActuel == Etat.Demarrage)
                ChangerEtat(Etat.Execution);
        }
        catch (OperationCanceledException)
        {
            // Session arrêtée pendant le démarrage
        }
        catch (Exception ex)
        {
            if (session != _session) return;
            Terminer();
            MessageBox.Show(
                "Impossible de démarrer le débogueur Python : " + ex.Message +
                "\n\nVérifiez que debugpy est installé : python -m pip install debugpy",
                "Exécuter et déboguer", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Ferme la session. Ne tue pas le processus (le terminal d'exécution s'en charge).</summary>
    public static void Terminer()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(Terminer);
            return;
        }

        _session++;
        try { _cts?.Cancel(); } catch (Exception) { }
        try { _flux?.Dispose(); } catch (Exception) { }
        try { _client?.Dispose(); } catch (Exception) { }
        _cts = null;
        _flux = null;
        _client = null;
        _threadId = null;
        _initialise = null;
        _fichiersPoints.Clear();
        Pile = new List<CadrePile>();
        CadreActif = 0;

        lock (_attentes)
        {
            foreach (var attente in _attentes.Values) attente.TrySetCanceled();
            _attentes.Clear();
        }

        var avaitPause = PositionPause != null;
        PositionPause = null;
        if (EtatActuel != Etat.Arrete) ChangerEtat(Etat.Arrete);
        if (avaitPause) PauseChange?.Invoke();
    }

    private static void ChangerEtat(Etat etat)
    {
        EtatActuel = etat;
        EtatChange?.Invoke();
    }

    private static void Ui(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.InvokeAsync(action);
    }

    // ------------------------------------------------------------------
    // Commandes (valables uniquement en pause)
    // ------------------------------------------------------------------

    public static void Continuer() => LancerCommande("continue");
    public static void PasSuivant() => LancerCommande("next");
    public static void PasEntrant() => LancerCommande("stepIn");
    public static void PasSortant() => LancerCommande("stepOut");

    // ------------------------------------------------------------------
    // Inspection : variables, évaluation (valable uniquement en pause)
    // ------------------------------------------------------------------

    private static string? Chaine(JsonElement e, string nom) =>
        e.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int Entier(JsonElement e, string nom) =>
        e.TryGetProperty(nom, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;

    public static async Task<List<Portee>> ObtenirPorteesAsync(int cadreId)
    {
        var resultat = new List<Portee>();
        if (EtatActuel != Etat.EnPause || _cts == null) return resultat;

        try
        {
            var r = await RequeteAsync("scopes", new { frameId = cadreId }, _cts.Token);
            if (r != null
                && r.Value.TryGetProperty("body", out var corps)
                && corps.TryGetProperty("scopes", out var portees))
            {
                foreach (var p in portees.EnumerateArray())
                    resultat.Add(new Portee(Chaine(p, "name") ?? "", Entier(p, "variablesReference")));
            }
        }
        catch (Exception)
        {
            // Session fermée ou débogueur occupé
        }
        return resultat;
    }

    public static async Task<List<VarInfo>> ObtenirVariablesAsync(int reference)
    {
        var resultat = new List<VarInfo>();
        if (EtatActuel != Etat.EnPause || _cts == null) return resultat;

        try
        {
            var r = await RequeteAsync("variables", new { variablesReference = reference }, _cts.Token);
            if (r != null
                && r.Value.TryGetProperty("body", out var corps)
                && corps.TryGetProperty("variables", out var variables))
            {
                foreach (var v in variables.EnumerateArray().Take(300))
                {
                    resultat.Add(new VarInfo(Chaine(v, "name") ?? "?", Chaine(v, "value") ?? "",
                        Chaine(v, "type"), Entier(v, "variablesReference")));
                }
            }
        }
        catch (Exception)
        {
            // Session fermée ou débogueur occupé
        }
        return resultat;
    }

    /// <summary>Évalue une expression dans le cadre choisi (survol). Null si l'évaluation échoue.</summary>
    public static async Task<string?> EvaluerAsync(string expression)
    {
        if (EtatActuel != Etat.EnPause || _cts == null || Pile.Count == 0) return null;

        try
        {
            var cadre = Pile[Math.Clamp(CadreActif, 0, Pile.Count - 1)];
            var r = await RequeteAsync("evaluate",
                new { expression, frameId = cadre.Id, context = "hover" }, _cts.Token);
            if (r != null && r.Value.TryGetProperty("body", out var corps))
                return Chaine(corps, "result");
        }
        catch (Exception)
        {
            // Expression invalide ou session fermée
        }
        return null;
    }

    private static async void LancerCommande(string commande)
    {
        if (EtatActuel != Etat.EnPause || _threadId == null || _cts == null) return;

        var threadId = _threadId.Value;
        var jeton = _cts.Token;
        PositionPause = null;
        Pile = new List<CadrePile>();
        ChangerEtat(Etat.Execution);
        PauseChange?.Invoke();

        try
        {
            await RequeteAsync(commande, new { threadId }, jeton);
        }
        catch (Exception)
        {
            // Session fermée entre-temps
        }
    }

    // ------------------------------------------------------------------
    // Points d'arrêt
    // ------------------------------------------------------------------

    private static async Task EnvoyerPointsSecuriseAsync(string? chemin)
    {
        try
        {
            if (_cts == null) return;
            await EnvoyerPointsAsync(chemin, _cts.Token);
        }
        catch (Exception)
        {
            // Session fermée ou débogueur occupé
        }
    }

    private static async Task EnvoyerPointsAsync(string? chemin, CancellationToken jeton)
    {
        var cibles = chemin != null ? new List<string> { chemin } : _fichiersPoints.ToList();
        foreach (var cible in cibles)
        {
            var lignes = PointsArretService.Obtenir(cible);
            await RequeteAsync("setBreakpoints", new
            {
                source = new { path = cible },
                breakpoints = lignes.Select(l =>
                {
                    var point = new Dictionary<string, object> { ["line"] = l };
                    var condition = PointsArretService.Condition(cible, l);
                    if (!string.IsNullOrWhiteSpace(condition)) point["condition"] = condition;
                    return point;
                }).ToArray(),
                lines = lignes.ToArray()
            }, jeton);

            if (lignes.Count > 0) _fichiersPoints.Add(cible);
            else _fichiersPoints.Remove(cible);
        }
    }

    // ------------------------------------------------------------------
    // Messages entrants
    // ------------------------------------------------------------------

    private static void Traiter(JsonElement racine, int session)
    {
        if (!racine.TryGetProperty("type", out var type)) return;

        switch (type.GetString())
        {
            case "response":
                if (!racine.TryGetProperty("request_seq", out var rs)) return;
                TaskCompletionSource<JsonElement>? attente;
                lock (_attentes)
                {
                    _attentes.Remove(rs.GetInt32(), out attente);
                }
                attente?.TrySetResult(racine);
                break;

            case "event":
                var evenement = racine.TryGetProperty("event", out var ev) ? ev.GetString() : null;
                var corps = racine.TryGetProperty("body", out var b) ? b : default;
                switch (evenement)
                {
                    case "initialized":
                        _initialise?.TrySetResult(true);
                        break;

                    case "stopped":
                        var threadId = corps.ValueKind == JsonValueKind.Object
                                       && corps.TryGetProperty("threadId", out var t)
                                       && t.ValueKind == JsonValueKind.Number
                            ? t.GetInt32()
                            : 1;
                        _ = SurArretAsync(threadId, session);
                        break;

                    case "terminated":
                    case "exited":
                        Terminer();
                        break;
                }
                break;
        }
    }

    private static async Task SurArretAsync(int threadId, int session)
    {
        try
        {
            var jeton = _cts?.Token ?? CancellationToken.None;
            var reponse = await RequeteAsync("stackTrace", new { threadId, startFrame = 0, levels = 40 }, jeton);
            if (session != _session) return;

            string? chemin = null;
            var ligne = 0;
            var pile = new List<CadrePile>();
            if (reponse != null
                && reponse.Value.TryGetProperty("body", out var corps)
                && corps.TryGetProperty("stackFrames", out var frames))
            {
                foreach (var frame in frames.EnumerateArray())
                {
                    string? cheminCadre = null;
                    if (frame.TryGetProperty("source", out var source))
                        cheminCadre = PointsArretService.Normaliser(Chaine(source, "path"));
                    pile.Add(new CadrePile(Entier(frame, "id"), Chaine(frame, "name") ?? "?", cheminCadre, Entier(frame, "line")));
                }
            }

            if (pile.Count > 0)
            {
                chemin = pile[0].Chemin;
                ligne = pile[0].Ligne;
            }

            CadreActif = 0;
            Pile = pile;
            _threadId = threadId;

            (string Chemin, int Ligne)? position = null;
            if (chemin != null && ligne > 0 && File.Exists(chemin))
                position = (chemin, ligne);
            PositionPause = position;

            ChangerEtat(Etat.EnPause);
            if (position != null)
                AppEvents.DemanderFichierALaLigne(position.Value.Chemin, position.Value.Ligne);
            PauseChange?.Invoke();
        }
        catch (Exception)
        {
            // Session fermée pendant la demande
        }
    }

    // ------------------------------------------------------------------
    // Protocole DAP : envoi, lecture, requêtes
    // ------------------------------------------------------------------

    private static async Task<JsonElement?> RequeteAsync(string commande, object arguments, CancellationToken jeton)
    {
        var flux = _flux ?? throw new InvalidOperationException("Débogueur non connecté.");
        var seq = Interlocked.Increment(ref _seq);
        var attente = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_attentes) _attentes[seq] = attente;

        await EnvoyerAsync(flux, new { seq, type = "request", command = commande, arguments }, jeton);
        var reponse = await attente.Task.WaitAsync(TimeSpan.FromSeconds(30), jeton);

        return reponse.TryGetProperty("success", out var ok) && ok.ValueKind == JsonValueKind.True
            ? reponse
            : null;
    }

    private static async Task EnvoyerAsync(NetworkStream flux, object message, CancellationToken jeton)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(message);
        var entete = Encoding.ASCII.GetBytes($"Content-Length: {json.Length}\r\n\r\n");

        await _verrouEcriture.WaitAsync(jeton);
        try
        {
            await flux.WriteAsync(entete, jeton);
            await flux.WriteAsync(json, jeton);
            await flux.FlushAsync(jeton);
        }
        finally
        {
            _verrouEcriture.Release();
        }
    }

    private static async Task BoucleLectureAsync(NetworkStream flux, int session, CancellationToken jeton)
    {
        try
        {
            while (!jeton.IsCancellationRequested)
            {
                using var doc = await LireMessageAsync(flux, jeton).ConfigureAwait(false);
                if (doc == null) break;

                var racine = doc.RootElement.Clone();
                Ui(() =>
                {
                    if (session == _session) Traiter(racine, session);
                });
            }
        }
        catch (Exception)
        {
            // Connexion fermée
        }

        Ui(() =>
        {
            if (session == _session) Terminer();
        });
    }

    private static async Task<JsonDocument?> LireMessageAsync(Stream flux, CancellationToken jeton)
    {
        var entete = new StringBuilder();
        var octet = new byte[1];
        while (true)
        {
            var n = await flux.ReadAsync(octet.AsMemory(0, 1), jeton).ConfigureAwait(false);
            if (n == 0) return null;
            entete.Append((char)octet[0]);

            var l = entete.Length;
            if (l >= 4 && entete[l - 1] == '\n' && entete[l - 2] == '\r'
                && entete[l - 3] == '\n' && entete[l - 4] == '\r')
                break;
        }

        var m = Regex.Match(entete.ToString(), @"Content-Length:\s*(\d+)", RegexOptions.IgnoreCase);
        if (!m.Success) return null;

        var longueur = int.Parse(m.Groups[1].Value);
        var corps = new byte[longueur];
        var lus = 0;
        while (lus < longueur)
        {
            var n = await flux.ReadAsync(corps.AsMemory(lus, longueur - lus), jeton).ConfigureAwait(false);
            if (n == 0) return null;
            lus += n;
        }

        return JsonDocument.Parse(corps);
    }
}