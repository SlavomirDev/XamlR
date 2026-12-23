namespace XamlR.Protocol;

/// <summary>Endpoint paths, header names, SignalR method names and well-known action names.</summary>
public static class XamlRConstants
{
    /// <summary>Default route prefix for all XamlR endpoints.</summary>
    public const string DefaultPathPrefix = "/_xamlr";

    /// <summary>
    /// <c>POST {prefix}/hello</c>: body is a <see cref="Messages.ClientHello"/> (serialized as <see cref="Messages.ClientMessage"/>);
    /// response is a <c>ServerMessage[]</c> starting with <see cref="Messages.HelloAck"/>.
    /// </summary>
    public const string HelloPath = "hello";

    /// <summary>
    /// <c>POST {prefix}/event</c>: body is a <see cref="Messages.ClientEvent"/> (serialized as <see cref="Messages.ClientMessage"/>);
    /// response is a <c>ServerMessage[]</c>.
    /// </summary>
    public const string EventPath = "event";

    /// <summary>
    /// <c>POST {prefix}/replay</c>: body is a <see cref="Messages.ClientReplay"/>; response is a <c>ServerMessage[]</c> with one
    /// <see cref="Messages.ReplayAck"/> (ARCHITECTURE §23).
    /// </summary>
    public const string ReplayPath = "replay";

    /// <summary>
    /// <c>GET {prefix}/screen/{**id}?p={parameter}</c>: response is a <c>ServerMessage[]</c>
    /// (normally one <see cref="Messages.ShowScreen"/>).
    /// </summary>
    public const string ScreenPath = "screen";

    /// <summary>Query string key carrying the navigation parameter for <see cref="ScreenPath"/>.</summary>
    public const string ScreenParameterQueryKey = "p";

    /// <summary>
    /// <c>GET {prefix}/template/{hash}</c>: immutable <see cref="Caching.TemplateContent"/> by content hash. Responds with
    /// <c>ETag: "{hash}"</c>, honours <c>If-None-Match</c> (304) and sets <c>Cache-Control: public, max-age=31536000, immutable</c>.
    /// Requires a valid session like the other endpoints; unknown hashes → 404.
    /// </summary>
    public const string TemplatePath = "template";

    /// <summary>
    /// <c>GET {prefix}/data/{**screenId}?key={key}&amp;{param}={value}...</c>: reloads one data source declared by the
    /// session's current screen (<see cref="Messages.ShowScreen.DataSources"/>). Only parameters declared by the screen may be
    /// overridden. Response: <c>ServerMessage[]</c> = <c>[UpdateValues{values:{key: data}}]</c> or <c>[ErrorMessage]</c>
    /// (401/403 for authorization, like events).
    /// </summary>
    public const string DataPath = "data";

    /// <summary>Query string key naming the data source key on <see cref="DataPath"/>.</summary>
    public const string DataKeyQueryKey = "key";

    /// <summary>
    /// <c>POST {prefix}/upload/{**screenId}?key={key}&amp;handler={handler}</c>: multipart upload of one file picked with
    /// <see cref="Actions.DevicePickFile"/> (ARCHITECTURE §19). The handler must be referenced by the current screen.
    /// Response: <c>ServerMessage[]</c> (<c>[UpdateValues]</c> or <c>[ErrorMessage]</c>; 413 too large, 415 type).
    /// </summary>
    public const string UploadPath = "upload";

    /// <summary>Query string key naming the value key on <see cref="UploadPath"/>.</summary>
    public const string UploadKeyQueryKey = "key";

    /// <summary>Query string key naming the server upload handler on <see cref="UploadPath"/>.</summary>
    public const string UploadHandlerQueryKey = "handler";

    /// <summary>
    /// Request header on <see cref="UploadPath"/> for an upload that was queued on the device while offline (ARCHITECTURE §19, §23):
    /// <c>{id};{ISO 8601}</c>, the queue entry id (applied at most once) and the time the user made the upload. The screen it names
    /// must allow its handler offline.
    /// </summary>
    public const string QueuedHeader = "XamlR-Queued";

    /// <summary>Multipart field on <see cref="UploadPath"/>: the screen's own values (JSON object) when the file was picked.</summary>
    public const string UploadValuesField = "values";

    /// <summary>
    /// Request header on <c>GET screen</c>: <c>miss</c> tells the server the client lost a template it had announced,
    /// so the server must send full XAML and stop assuming the client has that hash.
    /// </summary>
    public const string TemplateCacheHeader = "XamlR-Template-Cache";

    /// <summary>
    /// <c>POST {prefix}/sources</c>: body is a <see cref="Messages.ClientSources"/>; response is a <c>ServerMessage[]</c> with one
    /// <see cref="Messages.SourceValues"/> (ARCHITECTURE §28).
    /// </summary>
    public const string SourcesPath = "sources";

    /// <summary>
    /// Request header on <c>GET screen</c>: the tag of the client's saved copy of the screen and the tags of its cached shared source
    /// values, as <c>{tag};{key}={tag},{key}={tag}</c> (<see cref="Caching.SourceTags"/>, ARCHITECTURE §28).
    /// </summary>
    public const string HaveHeader = "XamlR-Have";

    /// <summary>SignalR hub path (relative to the prefix).</summary>
    public const string HubPath = "hub";

    /// <summary>HTTP header carrying the session id on <c>screen</c> and <c>event</c> requests.</summary>
    public const string SessionHeader = "XamlR-Session";

    /// <summary>
    /// HTTP header carrying the sign-in ticket (XamlR Ticket, see <see cref="Messages.SetTicket"/>) on every request and on the hub
    /// connection. Sent only to the XamlR server's own endpoints.
    /// </summary>
    public const string TicketHeader = "XamlR-Ticket";

    /// <summary>HTTP header carrying the caller's protocol version on every request.</summary>
    public const string ProtocolHeader = "XamlR-Protocol";

    /// <summary>Media type of all XamlR HTTP bodies.</summary>
    public const string JsonMediaType = "application/json";

    /// <summary>
    /// Management API used by the designer and CI (mapped only by <c>MapXamlRManagement()</c>, always behind an
    /// authorization policy). Paths are relative to the prefix. Bodies use <see cref="Serialization.XamlRJsonContext"/>.
    /// </summary>
    public static class Management
    {
        /// <summary><c>GET {prefix}/admin/manifest</c> → <see cref="XamlR.Protocol.Management.DesignerManifest"/>.</summary>
        public const string ManifestPath = "admin/manifest";

        /// <summary>
        /// Stored screens (authoring XAML, ARCHITECTURE §11):
        /// <c>GET admin/screens</c> → <c>ScreenSummary[]</c>;
        /// <c>GET admin/screens/{**id}</c> → <c>ScreenRecord</c> (404 when absent, <c>ETag</c> header);
        /// <c>PUT admin/screens/{**id}</c> body <c>SaveScreenRequest</c> → 201/200 <c>ScreenRecord</c>, 422 <c>ValidationReport</c>, 409 on an ETag mismatch;
        /// <c>DELETE admin/screens/{**id}</c> → 204, 404, 409.
        /// </summary>
        public const string ScreensPath = "admin/screens";

        /// <summary><c>POST {prefix}/admin/validate</c> body <c>ValidateScreenRequest</c> → <c>ValidationReport</c> (nothing is stored).</summary>
        public const string ValidatePath = "admin/validate";

        /// <summary><c>GET</c>/<c>PUT {prefix}/admin/resources</c> → current <see cref="Messages.ResourcePack"/> (PUT validates and bumps the version).</summary>
        public const string ResourcesPath = "admin/resources";
    }

    /// <summary>
    /// SignalR method names. Every payload is a JSON <see cref="string"/> produced by
    /// <see cref="Serialization.ProtocolSerializer"/>, so the hub never depends on SignalR's own serializer settings.
    /// </summary>
    public static class HubMethods
    {
        /// <summary>Client → server: <c>Task&lt;string&gt; Hello(string clientMessageJson)</c>; returns <c>ServerMessage[]</c> JSON.</summary>
        public const string Hello = "Hello";

        /// <summary>Client → server: <c>Task&lt;string&gt; Event(string clientMessageJson)</c>; returns <c>ServerMessage[]</c> JSON.</summary>
        public const string Event = "Event";

        /// <summary>Client → server: <c>Task&lt;string&gt; Resume(string clientMessageJson)</c>; returns <c>ServerMessage[]</c> JSON starting with <see cref="Messages.ResumeAck"/>.</summary>
        public const string Resume = "Resume";

        /// <summary>Server → client push: <c>Receive(string serverMessagesJson)</c> with a <c>ServerMessage[]</c> JSON array.</summary>
        public const string Receive = "Receive";
    }

    /// <summary>Well-known action names and prefixes.</summary>
    public static class Actions
    {
        /// <summary>Prefix of client-local actions (never sent to the server).</summary>
        public const string LocalPrefix = "local.";

        /// <summary>Prefix of device actions (handled on the client, never sent to the server).</summary>
        public const string DevicePrefix = "device.";

        /// <summary>Prefix of navigation actions (handled on the client, never sent to the server).</summary>
        public const string NavPrefix = "nav.";

        /// <summary>Prefix of data actions (handled on the client: reload a screen data source through the BFF).</summary>
        public const string DataPrefix = "data.";

        /// <summary>Reload a data source. Parameter: <c>key</c> or <c>key?page=2&amp;q=text</c>; the result replaces <c>Values[key]</c>.</summary>
        public const string DataLoad = "data.load";

        /// <summary>Load more of a list data source (paging). Parameter as for <see cref="DataLoad"/>; the result array is appended to <c>Values[key]</c>.</summary>
        public const string DataAppend = "data.append";

        /// <summary>Push a screen. Parameter: <c>screenId</c> or <c>screenId?parameter</c>.</summary>
        public const string NavPush = "nav.push";

        /// <summary>Go back. Parameter: optional count (default 1).</summary>
        public const string NavBack = "nav.back";

        /// <summary>Replace the current screen. Parameter as for <see cref="NavPush"/>.</summary>
        public const string NavReplace = "nav.replace";

        /// <summary>Navigate to a native (app-defined) Shell route; only routes on the client allow-list.</summary>
        public const string NavNative = "nav.native";

        /// <summary>Dial a phone number. Parameter: the number.</summary>
        public const string DeviceCall = "device.call";

        /// <summary>Open a URL. Parameter: an https URL; other schemes and non-allow-listed hosts are refused.</summary>
        public const string DeviceOpenUrl = "device.openUrl";

        /// <summary>Share text or a link. Parameter: the text.</summary>
        public const string DeviceShare = "device.share";

        /// <summary>Capture a photo. Parameter: the value key that receives the result.</summary>
        public const string DeviceCamera = "device.camera";

        /// <summary>Copy text to the clipboard. Parameter: the text.</summary>
        public const string DeviceClipboard = "device.clipboard";

        /// <summary>Read the current location. Parameter: the value key that receives <c>"lat,lon"</c>.</summary>
        public const string DeviceGeo = "device.geo";

        /// <summary>Set a value. Parameter: <c>key=expression</c> (expression language of <see cref="Expressions.RuleExpression"/>).</summary>
        public const string LocalSet = "local.set";

        /// <summary>Toggle a boolean value. Parameter: <c>key</c>.</summary>
        public const string LocalToggle = "local.toggle";

        /// <summary>Increment a numeric value. Parameter: <c>key</c> or <c>key,delta</c> (delta may be negative).</summary>
        public const string LocalInc = "local.inc";

        /// <summary>Append to a list. Parameter: <c>key=expression</c> (see <see cref="XamlR.Protocol.Actions.LocalListAction"/>).</summary>
        public const string LocalAdd = "local.add";

        /// <summary>Insert into a list. Parameter: <c>key,index=expression</c>.</summary>
        public const string LocalInsert = "local.insert";

        /// <summary>Remove from a list. Parameter: <c>key</c> (current item inside a template) or <c>key,index</c>.</summary>
        public const string LocalRemove = "local.remove";

        /// <summary>Move a list element. Parameter: <c>key,delta</c> (current item ± n) or <c>key,from,to</c>.</summary>
        public const string LocalMove = "local.move";

        /// <summary>Empty a list. Parameter: <c>key</c>.</summary>
        public const string LocalClear = "local.clear";

        /// <summary>Pick files. Parameter: <c>key?types=image/*,.pdf&amp;maxSize=5MB&amp;maxCount=3&amp;upload=handler&amp;source=files</c> (see <see cref="XamlR.Protocol.Files.FilePickOptions"/>).</summary>
        public const string DevicePickFile = "device.pickFile";
    }
}
