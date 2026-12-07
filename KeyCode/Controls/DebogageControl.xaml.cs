using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using KeyCode.Services;
using System.Windows.Documents;
using Microsoft.Win32;

namespace KeyCode.Controls;

/// <summary>
/// Panneau « Exécuter et déboguer » de la barre latérale gauche.
/// Il ne parle à rien directement : tout passe par AppEvents et Contexte.
/// </summary>
public partial class DebogageControl : UserControl
{
    private const string ContenuLaunchJson = """
        {
          "version": "0.2.0",
          "configurations": [
            {
              "name": "Exécuter le fichier actif",
              "type": "keycode",
              "request": "launch",
              "program": "${file}"
            }
          ]
        }
        """;

    public DebogageControl()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            PointsArretService.PointsChanges -= SurPointsChanges;
            PointsArretService.PointsChanges += SurPointsChanges;
            RafraichirPoints();
        };
        Unloaded += (_, _) =>
        {
            PointsArretService.PointsChanges -= SurPointsChanges;
            DebogageService.EtatChange -= MettreAJourEtat;
            DebogageService.PauseChange -= MettreAJourEtat;
            DebogageService.PauseChange -= SurPause;
            AppEvents.DossierOuvert -= SurDossierOuvert;
            AppEvents.DossierModifieParIA -= SurModification;
            AppEvents.FichierEnregistre -= SurFichierEnregistre;
        };
        DebogageService.EtatChange += MettreAJourEtat;
        DebogageService.PauseChange += MettreAJourEtat;
        DebogageService.PauseChange += SurPause;
        AppEvents.DossierOuvert += SurDossierOuvert;
        AppEvents.DossierModifieParIA += SurModification;
        AppEvents.FichierEnregistre += SurFichierEnregistre;
        RafraichirConfigs();
        MettreAJourEtat();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) RafraichirPoints();
        };
    }

    private void SurPointsChanges(string? chemin, object? source) =>
        Dispatcher.InvokeAsync(RafraichirPoints);

    private void Continuer_Click(object sender, RoutedEventArgs e) => AppEvents.DemanderActionDebogage("continuer");
    private void Pas_Click(object sender, RoutedEventArgs e) => AppEvents.DemanderActionDebogage("pas");
    private void Entrer_Click(object sender, RoutedEventArgs e) => AppEvents.DemanderActionDebogage("entrer");
    private void Sortir_Click(object sender, RoutedEventArgs e) => AppEvents.DemanderActionDebogage("sortir");
    private void Arreter_Click(object sender, RoutedEventArgs e) => AppEvents.DemanderActionDebogage("arreter");

    private void MettreAJourEtat()
    {
        var etat = DebogageService.EtatActuel;
        BarreDebogage.Visibility = etat == DebogageService.Etat.Arrete ? Visibility.Collapsed : Visibility.Visible;

        var position = DebogageService.PositionPause;
        TexteEtat.Text = etat switch
        {
            DebogageService.Etat.Demarrage => "Démarrage du débogueur…",
            DebogageService.Etat.Execution => "Programme en cours d'exécution…",
            DebogageService.Etat.EnPause => position != null
                ? $"En pause : {Path.GetFileName(position.Value.Chemin)}, ligne {position.Value.Ligne}"
                : "En pause",
            _ => ""
        };

        var pause = etat == DebogageService.Etat.EnPause;
        BtnContinuer.IsEnabled = pause;
        BtnPas.IsEnabled = pause;
        BtnEntrer.IsEnabled = pause;
        BtnSortir.IsEnabled = pause;
        BtnArreter.IsEnabled = etat != DebogageService.Etat.Arrete;
        if (!pause) ZoneInspection.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------
    // Variables et pile d'appels (en pause)
    // ------------------------------------------------------------------

    private int _versionInspection;

    private void SurPause() => _ = RafraichirInspectionAsync();

    private async Task RafraichirInspectionAsync()
    {
        var version = ++_versionInspection;

        if (DebogageService.EtatActuel != DebogageService.Etat.EnPause)
        {
            ZoneInspection.Visibility = Visibility.Collapsed;
            ArbreVariables.Items.Clear();
            ListePile.Children.Clear();
            return;
        }

        ZoneInspection.Visibility = Visibility.Visible;
        AfficherPile();
        ArbreVariables.Items.Clear();

        var pile = DebogageService.Pile;
        if (pile.Count == 0) return;
        var cadre = pile[Math.Clamp(DebogageService.CadreActif, 0, pile.Count - 1)];

        var portees = await DebogageService.ObtenirPorteesAsync(cadre.Id);
        if (version != _versionInspection) return;

        var premiere = true;
        foreach (var portee in portees)
        {
            var noeud = CreerNoeud(portee.Nom, "", portee.Reference, true);
            ArbreVariables.Items.Add(noeud);
            if (premiere)
            {
                noeud.IsExpanded = true;
                premiere = false;
            }
        }
    }

    private void AfficherPile()
    {
        ListePile.Children.Clear();
        var pile = DebogageService.Pile;

        for (var i = 0; i < pile.Count; i++)
        {
            var index = i;
            var cadre = pile[i];

            var lieu = new TextBlock
            {
                Text = cadre.Chemin != null ? $"{Path.GetFileName(cadre.Chemin)}:{cadre.Ligne}" : "",
                FontSize = 11,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeManager.Pinceau("ThemeTexteSecondaire")
            };
            DockPanel.SetDock(lieu, Dock.Right);

            var ligne = new DockPanel();
            ligne.Children.Add(lieu);
            ligne.Children.Add(new TextBlock
            {
                Text = cadre.Nom,
                FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = ThemeManager.Pinceau("ThemeTexte")
            });

            var fond = new Border
            {
                Padding = new Thickness(4, 2, 4, 2),
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = cadre.Chemin ?? cadre.Nom,
                Background = index == DebogageService.CadreActif
                    ? ThemeManager.Pinceau("ThemeListeSelection")
                    : System.Windows.Media.Brushes.Transparent,
                Child = ligne
            };

            fond.MouseLeftButtonUp += (_, _) =>
            {
                DebogageService.CadreActif = index;
                if (cadre.Chemin != null && File.Exists(cadre.Chemin))
                    AppEvents.DemanderFichierALaLigne(cadre.Chemin, cadre.Ligne);
                _ = RafraichirInspectionAsync();
            };

            ListePile.Children.Add(fond);
        }
    }

    private TreeViewItem CreerNoeud(string nom, string valeur, int reference, bool estPortee = false)
    {
        var entete = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
        if (estPortee)
        {
            entete.Text = nom;
            entete.FontWeight = FontWeights.SemiBold;
            entete.Foreground = ThemeManager.Pinceau("ThemeTexte");
        }
        else
        {
            entete.Inlines.Add(new Run(nom) { Foreground = ThemeManager.Pinceau("ThemeLien") });
            entete.Inlines.Add(new Run(" = ") { Foreground = ThemeManager.Pinceau("ThemeTexteSecondaire") });
            entete.Inlines.Add(new Run(valeur) { Foreground = ThemeManager.Pinceau("ThemeTexte") });
            entete.ToolTip = $"{nom} = {valeur}";
        }

        var noeud = new TreeViewItem { Header = entete };
        if (reference > 0)
        {
            noeud.Items.Add("…");
            noeud.Expanded += async (_, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, noeud)) return;
                e.Handled = true;
                if (noeud.Items.Count != 1 || noeud.Items[0] is not string) return;

                noeud.Items.Clear();
                var enfants = await DebogageService.ObtenirVariablesAsync(reference);
                foreach (var v in enfants)
                    noeud.Items.Add(CreerNoeud(v.Nom, v.Valeur, v.Reference));
            };
        }
        return noeud;
    }

    // ------------------------------------------------------------------
    // Configurations de launch.json
    // ------------------------------------------------------------------

    private bool _chargementConfigs;

    private void SurDossierOuvert(string _) => Dispatcher.InvokeAsync(RafraichirConfigs);
    private void SurModification() => Dispatcher.InvokeAsync(RafraichirConfigs);

    private void SurFichierEnregistre(string chemin)
    {
        if (chemin.EndsWith("launch.json", StringComparison.OrdinalIgnoreCase))
            Dispatcher.InvokeAsync(RafraichirConfigs);
    }

    private void RafraichirConfigs()
    {
        var configs = LaunchJsonService.Lire(Contexte.DossierRacine, null, out _);

        _chargementConfigs = true;
        ListeConfigs.Items.Clear();
        foreach (var c in configs) ListeConfigs.Items.Add(c.Nom);
        ZoneConfigs.Visibility = configs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (configs.Count > 0)
        {
            var index = configs.FindIndex(c => c.Nom == LaunchJsonService.NomActif);
            ListeConfigs.SelectedIndex = index >= 0 ? index : 0;
            LaunchJsonService.NomActif = configs[ListeConfigs.SelectedIndex].Nom;
        }
        else
        {
            LaunchJsonService.NomActif = null;
        }
        _chargementConfigs = false;
    }

    private void Config_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_chargementConfigs) return;
        if (ListeConfigs.SelectedItem is string nom) LaunchJsonService.NomActif = nom;
    }

    private void ToutSupprimerPoints_Click(object sender, RoutedEventArgs e) =>
        PointsArretService.ToutSupprimer();

    private void RafraichirPoints()
    {
        ListePoints.Children.Clear();
        var tous = PointsArretService.ObtenirTous();
        TitrePoints.Text = tous.Count == 0 ? "POINTS D'ARRÊT" : $"POINTS D'ARRÊT ({tous.Count})";
        AucunPoint.Visibility = tous.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var (chemin, ligne) in tous)
        {
            var cheminCapture = chemin;
            var ligneCapture = ligne;

            var rangee = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 2, 0, 2),
                Background = System.Windows.Media.Brushes.Transparent,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = chemin
            };
            rangee.Children.Add(new TextBlock
            {
                Text = "●",
                FontSize = 12,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xE5, 0x14, 0x00))
            });
            rangee.Children.Add(new TextBlock
            {
                Text = $"{Path.GetFileName(chemin)}   :{ligne}"
                       + (PointsArretService.Condition(chemin, ligne) is { Length: > 0 } cond ? $"   [{cond}]" : ""),
                FontSize = 12.5,
                Foreground = ThemeManager.Pinceau("ThemeTexte")
            });
            rangee.MouseLeftButtonUp += (_, _) => AppEvents.DemanderFichierALaLigne(cheminCapture, ligneCapture);
            ListePoints.Children.Add(rangee);
        }
    }

    private void OuvrirFichier_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Ouvrir un fichier à exécuter ou déboguer" };
        if (dlg.ShowDialog() == true)
            AppEvents.DemanderFichier(dlg.FileName);
    }

    private void Executer_Click(object sender, RoutedEventArgs e) =>
        AppEvents.DemanderActionDebogage("executer");

    private void Terminal_Click(object sender, RoutedEventArgs e) =>
        AppEvents.DemanderActionDebogage("terminal");

    private void Conversation_Click(object sender, RoutedEventArgs e) =>
        AppEvents.DemanderActionDebogage("gemini");

    private void LaunchJson_Click(object sender, RoutedEventArgs e)
    {
        var racine = Contexte.DossierRacine;
        if (string.IsNullOrWhiteSpace(racine) || !Directory.Exists(racine))
        {
            MessageBox.Show("Ouvrez d'abord un dossier pour créer un fichier launch.json.",
                "Exécuter et déboguer", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            var dossier = Path.Combine(racine, ".vscode");
            var fichier = Path.Combine(dossier, "launch.json");

            if (!File.Exists(fichier))
            {
                Directory.CreateDirectory(dossier);
                File.WriteAllText(fichier, ContenuLaunchJson, new UTF8Encoding(false));
                AppEvents.SignalerDossierModifieParIA(); // recharge l'explorateur
            }

            AppEvents.DemanderFichier(fichier);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Impossible de créer launch.json : " + ex.Message,
                "Exécuter et déboguer", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}