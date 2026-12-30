using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HarnessHub.Client.Data;
using HarnessHub.Client.ViewModels.Chat;
using HarnessHub.Client.Localization;

namespace HarnessHub.Client.Views.Chat;

/// <summary>
/// Attachments under a bubble (2026-11-10 一期 R5 + 2026-11-25 网页作品内嵌预览卡片): images as a row of square tiles
/// shown five at a time with batch paging, HTML/<c>.hhweb</c> attachments as inline isolated preview cards with
/// top-right「界面 / 源码」switching, download/export, and standalone window pop-out, and other files as a short
/// scrollable text list. Paging and web-card view attachment reset cleanly whenever the bound list changes or the
/// container unloads, so virtualized container recycling never leaks state or renders off-screen cards.
/// </summary>
public partial class AttachmentGallery : UserControl
{
    public const int BatchSize = 5;

    public static readonly DependencyProperty AttachmentsProperty = DependencyProperty.Register(
        nameof(Attachments), typeof(IReadOnlyList<MessageAttachmentViewModel>), typeof(AttachmentGallery),
        new PropertyMetadata(null, (element, _) => ((AttachmentGallery)element).Rebuild()));

    public static readonly DependencyProperty WrapImagesProperty = DependencyProperty.Register(
        nameof(WrapImages), typeof(bool), typeof(AttachmentGallery), new PropertyMetadata(false));

    private MessageAttachmentViewModel[] images = [];
    private MessageAttachmentViewModel[] webItems = [];
    private bool webItemsAttached;
    private int page;

    public AttachmentGallery()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
    }

    public IReadOnlyList<MessageAttachmentViewModel>? Attachments
    {
        get => (IReadOnlyList<MessageAttachmentViewModel>?)GetValue(AttachmentsProperty);
        set => SetValue(AttachmentsProperty, value);
    }

    public bool WrapImages
    {
        get => (bool)GetValue(WrapImagesProperty);
        set => SetValue(WrapImagesProperty, value);
    }

    private bool ShouldAttachWebCards => IsLoaded && IsVisible;

    /// <summary>Images whose thumbnail cannot be read are listed with the files, so nothing shows as a blank tile.</summary>
    private void Rebuild()
    {
        DetachCurrentWebItems();

        var all = Attachments ?? [];
        images = all.Where(item => item.IsImage && !item.ThumbnailFailed).ToArray();
        webItems = all.Where(item => item.IsWebPreviewable).ToArray();
        var files = all.Where(item => !images.Contains(item) && !item.IsWebPreviewable).ToArray();
        page = 0;
        WebCards.ItemsSource = webItems;
        WebCards.Visibility = webItems.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FileRows.ItemsSource = files;
        FileArea.Visibility = files.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ImageArea.Visibility = images.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ShowPage();

        if (ShouldAttachWebCards)
        {
            AttachCurrentWebItems();
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (ShouldAttachWebCards)
        {
            AttachCurrentWebItems();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        DetachCurrentWebItems();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (ShouldAttachWebCards)
        {
            AttachCurrentWebItems();
        }
        else
        {
            DetachCurrentWebItems();
        }
    }

    private void AttachCurrentWebItems()
    {
        if (webItemsAttached || webItems.Length == 0) return;
        webItemsAttached = true;
        foreach (var item in webItems)
        {
            item.AttachInlinePreview(this);
        }
    }

    private void DetachCurrentWebItems()
    {
        if (!webItemsAttached) return;
        webItemsAttached = false;
        foreach (var item in webItems)
        {
            item.DetachInlinePreview(this);
        }
    }

    private int PageCount => Math.Max(1, (images.Length + BatchSize - 1) / BatchSize);

    private void ShowPage()
    {
        page = Math.Clamp(page, 0, PageCount - 1);
        ImageTiles.ItemsSource = images.Skip(page * BatchSize).Take(BatchSize).ToArray();
        Pager.Visibility = images.Length > BatchSize ? Visibility.Visible : Visibility.Collapsed;
        PageText.Text = string.Create(CultureInfo.InvariantCulture, $"{page + 1}/{PageCount}");
        PrevButton.IsEnabled = page > 0;
        NextButton.IsEnabled = page < PageCount - 1;
        System.Windows.Automation.AutomationProperties.SetName(Pager, Loc.F("Chat.0562", page + 1, PageCount, images.Length));
    }

    private void OnPrevious(object sender, RoutedEventArgs args)
    {
        page--;
        ShowPage();
    }

    private void OnNext(object sender, RoutedEventArgs args)
    {
        page++;
        ShowPage();
    }

    private Window? ResolveHostWindow()
    {
        if (Window.GetWindow(this) is { } direct) return direct;
        for (DependencyObject? current = this; current is not null;
             current = current is Visual or Visual3D ? VisualTreeHelper.GetParent(current) : null)
        {
            if (LogicalTreeHelper.GetParent(current) is Popup { PlacementTarget: { } target })
                return Window.GetWindow(target);
        }

        return null;
    }

    private void OnWebPopOutClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: MessageAttachmentViewModel attachment })
        {
            attachment.OpenPreview(attachment.ActiveInlineTab, ResolveHostWindow());
        }
    }

    private void OnWebCanvasPreviewClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: MessageAttachmentViewModel attachment })
        {
            attachment.OpenPreview(WebPreviewTab.Preview, ResolveHostWindow());
        }
    }

    private async void OnWebSaveAsClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: MessageAttachmentViewModel attachment })
        {
            _ = await attachment.SaveAsAsync(ResolveHostWindow());
        }
    }

    private async void OnWebSaveArtifactClick(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: MessageAttachmentViewModel attachment })
        {
            _ = await attachment.SaveArtifactFolderAsync(ResolveHostWindow());
        }
    }
}
