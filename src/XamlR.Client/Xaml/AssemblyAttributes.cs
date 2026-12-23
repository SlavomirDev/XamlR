using XamlR.Protocol.Xaml;

// Maps the XamlR XAML namespace (xr:) to the attached properties in XamlR.Client.Xaml. The loader also rewrites
// xr: to an explicit clr-namespace before LoadFromXaml, so loading never depends on assembly scanning.
[assembly: Microsoft.Maui.Controls.XmlnsDefinition(XamlNamespaces.XamlR, "XamlR.Client.Xaml")]
[assembly: Microsoft.Maui.Controls.XmlnsPrefix(XamlNamespaces.XamlR, "xr")]
