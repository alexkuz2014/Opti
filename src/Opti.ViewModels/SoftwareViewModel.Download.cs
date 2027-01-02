using CommunityToolkit.Mvvm.Input;
using Opti.Core.Software;

namespace Opti.ViewModels;

public sealed partial class SoftwareViewModel
{
    // Browser-owned download only: never write, execute or verify an installer locally.
    // The catalog identity check also rejects caller-created copies of catalog entries.
    private bool CanDownload(SoftwareEntry? entry) =>
        ReferenceEquals(Main.CurrentPage,this) && SoftwareCatalog.DirectAssetFor(entry) is { } asset &&
        Uri.TryCreate(asset.Url,UriKind.Absolute,out var uri) && uri.Scheme==Uri.UriSchemeHttps &&
        uri.Host=="github.com" && uri.IsDefaultPort && uri.UserInfo.Length==0 &&
        uri.Query.Length==0 && uri.Fragment.Length==0 &&
        uri.OriginalString=="https://github.com"+uri.AbsolutePath &&
        uri.AbsolutePath.EndsWith("/"+asset.FileName,StringComparison.Ordinal);

    [RelayCommand(CanExecute=nameof(CanDownload))]
    private void Download(SoftwareEntry? entry)
    {
        if(CanDownload(entry) && SoftwareCatalog.DirectAssetFor(entry) is { } asset)
            Main.Services.OpenPath(asset.Url);
    }
}
