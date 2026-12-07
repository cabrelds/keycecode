using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace KeyCode.Services;

/// <summary>
/// Marge de gauche de l'éditeur : points d'arrêt rouges (clic ou F9).
/// Les lignes sont suivies par des ancres : elles bougent avec le texte.
/// </summary>
public sealed class PointsArretMarge : AbstractMargin
{
    private static readonly Brush _rouge = Creer(Color.FromRgb(0xE5, 0x14, 0x00));
    private static readonly Brush _survol = Creer(Color.FromArgb(0x66, 0xE5, 0x14, 0x00));
    private static readonly Brush _jaune = Creer(Color.FromRgb(0xFF, 0xCC, 0x00));
    private static readonly Brush _fondPause = Creer(Color.FromArgb(0x55, 0xFF, 0xD2, 0x00));

    private readonly TextEditor _editeur;
    private readonly List<TextAnchor> _ancres = new();
    private readonly Dictionary<TextAnchor, string> _conditions = new();
    private ToolTip? _infobulle;
    private int _numeroSurvol;
    private TextDocument? _document;
    private string? _chemin;
    private int _longueurAvant;
    private int _ligneSurvol;

    public PointsArretMarge(TextEditor editeur)
    {
        _editeur = editeur;
        editeur.TextArea.TextView.BackgroundRenderers.Add(new RenduLignePause(this));
        editeur.TextArea.TextView.MouseHover += SurSurvolTexte;
        editeur.TextArea.TextView.MouseHoverStopped += (_, _) => FermerInfobulle();
    }

    /// <summary>Ligne en pause dans ce fichier, sinon 0.</summary>
    private int LignePause()
    {
        var p = DebogageService.PositionPause;
        return p != null && _chemin != null
               && string.Equals(p.Value.Chemin, _chemin, StringComparison.OrdinalIgnoreCase)
            ? p.Value.Ligne
            : 0;
    }

    /// <summary>Redessine la marge et la surbrillance de la ligne en pause.</summary>
    public void MettreAJourPause()
    {
        FermerInfobulle();
        InvalidateVisual();
        _editeur.TextArea.TextView.InvalidateLayer(KnownLayer.Background);
    }

    private sealed class RenduLignePause : IBackgroundRenderer
    {
        private readonly PointsArretMarge _marge;

        public RenduLignePause(PointsArretMarge marge) => _marge = marge;

        public KnownLayer Layer => KnownLayer.Background;

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            var ligne = _marge.LignePause();
            var doc = textView.Document;
            if (ligne <= 0 || doc == null || ligne > doc.LineCount || !textView.VisualLinesValid) return;

            foreach (var r in BackgroundGeometryBuilder.GetRectsForSegment(textView, doc.GetLineByNumber(ligne)))
                drawingContext.DrawRectangle(_fondPause, null, new Rect(0, r.Top, textView.ActualWidth, r.Height));
        }
    }

    private static Brush Creer(Color couleur)
    {
        var pinceau = new SolidColorBrush(couleur);
        pinceau.Freeze();
        return pinceau;
    }

    /// <summary>Relit les points du fichier (appelé à chaque Configurer, rechargement ou changement externe).</summary>
    public void Recharger(string? chemin)
    {
        _chemin = PointsArretService.Normaliser(chemin);

        var doc = _editeur.Document;
        if (!ReferenceEquals(doc, _document))
        {
            if (_document != null)
            {
                _document.Changing -= SurChanging;
                _document.Changed -= SurChanged;
            }
            _document = doc;
            if (_document != null)
            {
                _document.Changing += SurChanging;
                _document.Changed += SurChanged;
            }
        }

        _ancres.Clear();
        _conditions.Clear();
        if (_document != null && _chemin != null)
        {
            foreach (var ligne in PointsArretService.Obtenir(_chemin))
            {
                if (ligne < 1 || ligne > _document.LineCount) continue;
                var ancre = CreerAncre(_document, ligne);
                _ancres.Add(ancre);
                var condition = PointsArretService.Condition(_chemin, ligne);
                if (!string.IsNullOrWhiteSpace(condition)) _conditions[ancre] = condition;
            }
        }

        InvalidateVisual();
    }

    /// <summary>Pose ou retire le point d'arrêt de la ligne (sans effet sur un onglet jamais enregistré).</summary>
    public void Basculer(int ligne)
    {
        if (_document == null || _chemin == null) return;
        if (ligne < 1 || ligne > _document.LineCount) return;

        _ancres.RemoveAll(a => a.IsDeleted);
        var existants = _ancres.Where(a => a.Line == ligne).ToList();
        if (existants.Count > 0)
        {
            foreach (var a in existants)
            {
                _ancres.Remove(a);
                _conditions.Remove(a);
            }
        }
        else
        {
            _ancres.Add(CreerAncre(_document, ligne));
        }

        Synchroniser();
    }

    // ------------------------------------------------------------------
    // Point conditionnel (clic droit) et valeur au survol (en pause)
    // ------------------------------------------------------------------

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        var ligne = LigneSous(e);
        if (ligne <= 0 || _document == null || _chemin == null) return;

        e.Handled = true;
        ModifierCondition(ligne);
    }

    /// <summary>Saisie de la condition d'un point (le point est créé s'il n'existe pas). Vide = sans condition.</summary>
    public void ModifierCondition(int ligne)
    {
        if (_document == null || _chemin == null || ligne < 1 || ligne > _document.LineCount) return;

        _ancres.RemoveAll(a => a.IsDeleted);
        var ancre = _ancres.FirstOrDefault(a => a.Line == ligne);
        var actuelle = ancre != null && _conditions.TryGetValue(ancre, out var c) ? c : "";

        var saisie = DemanderTexte(Window.GetWindow(_editeur), "Point d'arrêt conditionnel",
            $"Condition Python pour la ligne {ligne} (laisser vide pour aucune) :", actuelle);
        if (saisie == null) return;

        if (ancre == null)
        {
            ancre = CreerAncre(_document, ligne);
            _ancres.Add(ancre);
        }

        if (saisie.Length == 0) _conditions.Remove(ancre);
        else _conditions[ancre] = saisie;

        Synchroniser();
    }

    private static string? DemanderTexte(Window? proprietaire, string titre, string question, string initial)
    {
        var champ = new TextBox
        {
            Text = initial,
            Margin = new Thickness(0, 8, 0, 14),
            Style = (Style)Application.Current.FindResource("ChampVsCode")
        };
        var ok = new Button
        {
            Content = "OK",
            Width = 80,
            IsDefault = true,
            Margin = new Thickness(0, 0, 8, 0),
            Style = (Style)Application.Current.FindResource("BoutonPrimaireVsCode")
        };
        var annuler = new Button
        {
            Content = "Annuler",
            Width = 80,
            IsCancel = true,
            Style = (Style)Application.Current.FindResource("BoutonSecondaireVsCode")
        };

        var boutons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        boutons.Children.Add(ok);
        boutons.Children.Add(annuler);

        var contenu = new StackPanel { Margin = new Thickness(16) };
        contenu.Children.Add(new TextBlock
        {
            Text = question,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeManager.Pinceau("ThemeTexte")
        });
        contenu.Children.Add(champ);
        contenu.Children.Add(boutons);

        var fenetre = new Window
        {
            Title = titre,
            Content = contenu,
            Width = 420,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            Background = ThemeManager.Pinceau("ThemeFondSecondaire"),
            Foreground = ThemeManager.Pinceau("ThemeTexte"),
            WindowStartupLocation = proprietaire != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = proprietaire
        };

        ok.Click += (_, _) => fenetre.DialogResult = true;
        fenetre.Loaded += (_, _) => { champ.Focus(); champ.SelectAll(); };

        return fenetre.ShowDialog() == true ? champ.Text.Trim() : null;
    }

    private static bool EstMot(char c) => char.IsLetterOrDigit(c) || c == '_';

    private async void SurSurvolTexte(object? sender, MouseEventArgs e)
    {
        if (DebogageService.EtatActuel != DebogageService.Etat.EnPause || _document == null) return;

        var position = _editeur.GetPositionFromPoint(e.GetPosition(_editeur));
        if (position == null) return;

        var offset = _document.GetOffset(position.Value.Location);
        string expression;

        if (_editeur.SelectionLength > 0
            && offset >= _editeur.SelectionStart
            && offset <= _editeur.SelectionStart + _editeur.SelectionLength
            && !_editeur.SelectedText.Contains('\n'))
        {
            expression = _editeur.SelectedText.Trim();
        }
        else
        {
            var debut = offset;
            var fin = offset;
            while (debut > 0 && EstMot(_document.GetCharAt(debut - 1))) debut--;
            while (fin < _document.TextLength && EstMot(_document.GetCharAt(fin))) fin++;
            if (fin <= debut) return;

            // obj.attribut : remonte la chaîne de points
            while (debut > 1 && _document.GetCharAt(debut - 1) == '.' && EstMot(_document.GetCharAt(debut - 2)))
            {
                debut--;
                while (debut > 0 && EstMot(_document.GetCharAt(debut - 1))) debut--;
            }
            expression = _document.GetText(debut, fin - debut);
        }

        if (expression.Length == 0 || expression.Length > 200 || char.IsDigit(expression[0])) return;

        var numero = ++_numeroSurvol;
        var valeur = await DebogageService.EvaluerAsync(expression);
        if (numero != _numeroSurvol || valeur == null) return;
        if (DebogageService.EtatActuel != DebogageService.Etat.EnPause) return;

        FermerInfobulle();
        if (valeur.Length > 300) valeur = valeur[..300] + "…";
        _infobulle = new ToolTip
        {
            Content = $"{expression} = {valeur}",
            PlacementTarget = _editeur,
            Placement = PlacementMode.Mouse,
            IsOpen = true
        };
    }

    private void FermerInfobulle()
    {
        _numeroSurvol++;
        if (_infobulle == null) return;
        _infobulle.IsOpen = false;
        _infobulle = null;
    }

    private static TextAnchor CreerAncre(TextDocument doc, int ligne)
    {
        var ancre = doc.CreateAnchor(doc.GetLineByNumber(ligne).Offset);
        ancre.MovementType = AnchorMovementType.AfterInsertion;
        return ancre;
    }

    private void Synchroniser()
    {
        if (_chemin == null) return;

        _ancres.RemoveAll(a => a.IsDeleted);
        foreach (var morte in _conditions.Keys.Where(k => k.IsDeleted).ToList())
            _conditions.Remove(morte);

        var conditions = new Dictionary<int, string>();
        foreach (var a in _ancres)
        {
            if (_conditions.TryGetValue(a, out var condition) && !string.IsNullOrWhiteSpace(condition))
                conditions[a.Line] = condition;
        }

        var lignes = _ancres.Select(a => a.Line).Distinct().OrderBy(l => l).ToList();
        PointsArretService.Definir(_chemin, lignes, this, conditions);

        InvalidateVisual();
    }

    private void SurChanging(object? sender, DocumentChangeEventArgs e)
    {
        _longueurAvant = _document?.TextLength ?? 0;
    }

    private void SurChanged(object? sender, DocumentChangeEventArgs e)
    {
        // Remplacement complet du texte (rechargement, tout sélectionner + coller) : les ancres sont perdues.
        // On garde les points enregistrés et on reconstruit les ancres juste après.
        if (_longueurAvant > 0 && e.Offset == 0 && e.RemovalLength >= _longueurAvant)
        {
            Dispatcher.BeginInvoke(() => Recharger(_chemin));
            return;
        }

        Synchroniser();
    }

    // ------------------------------------------------------------------
    // Affichage et souris
    // ------------------------------------------------------------------

    protected override Size MeasureOverride(Size availableSize) => new(18, 0);

    protected override void OnTextViewChanged(TextView oldTextView, TextView newTextView)
    {
        if (oldTextView != null) oldTextView.VisualLinesChanged -= SurLignesVisuelles;
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView != null) newTextView.VisualLinesChanged += SurLignesVisuelles;
        InvalidateVisual();
    }

    private void SurLignesVisuelles(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext dc)
    {
        // Rectangle transparent : sans lui, la marge ne reçoit pas les clics
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight));

        var tv = TextView;
        if (tv == null || !tv.VisualLinesValid) return;

        _ancres.RemoveAll(a => a.IsDeleted);
        var lignes = new HashSet<int>(_ancres.Select(a => a.Line));
        var lignePause = LignePause();
        var lignesCond = new HashSet<int>(_ancres.Where(a => _conditions.ContainsKey(a)).Select(a => a.Line));

        foreach (var vl in tv.VisualLines)
        {
            var numero = vl.FirstDocumentLine.LineNumber;
            var pose = lignes.Contains(numero);
            var enPause = numero == lignePause;
            if (!pose && !enPause && numero != _ligneSurvol) continue;

            var y = vl.VisualTop - tv.VerticalOffset;
            var centre = new Point(ActualWidth / 2, y + vl.Height / 2);
            if (pose || numero == _ligneSurvol)
                dc.DrawEllipse(pose ? _rouge : _survol, null, centre, 5, 5);

            if (pose && lignesCond.Contains(numero))
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(centre.X - 2.5, centre.Y - 2, 5, 1.2));
                dc.DrawRectangle(Brushes.White, null, new Rect(centre.X - 2.5, centre.Y + 0.8, 5, 1.2));
            }

            if (enPause)
            {
                var fleche = new StreamGeometry();
                using (var ctx = fleche.Open())
                {
                    ctx.BeginFigure(new Point(centre.X - 5, centre.Y - 5), true, true);
                    ctx.LineTo(new Point(centre.X + 6, centre.Y), true, false);
                    ctx.LineTo(new Point(centre.X - 5, centre.Y + 5), true, false);
                }
                fleche.Freeze();
                dc.DrawGeometry(_jaune, null, fleche);
            }
        }
    }

    private int LigneSous(MouseEventArgs e)
    {
        var tv = TextView;
        if (tv == null || !tv.VisualLinesValid) return 0;

        var y = e.GetPosition(tv).Y + tv.VerticalOffset;
        var vl = tv.GetVisualLineFromVisualTop(y);
        return vl?.FirstDocumentLine.LineNumber ?? 0;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var ligne = LigneSous(e);
        if (ligne == _ligneSurvol) return;
        _ligneSurvol = ligne;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _ligneSurvol = 0;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        var ligne = LigneSous(e);
        if (ligne <= 0) return;

        Basculer(ligne);
        e.Handled = true;
    }
}