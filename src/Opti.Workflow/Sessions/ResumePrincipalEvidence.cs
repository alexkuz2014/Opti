using System.Xml;
using System.Xml.Linq;

namespace Opti.Workflow.Sessions;

// Only fixed enums/booleans are retained in the principal receipt. Raw COM strings are
// temporary arguments; never put the returned SID, account name, XML or path in a diagnostic.
internal enum ResumePrincipalUser { Missing, ExactSid, ResolvedSid, Different, Unreadable }
internal enum ResumePrincipalLogon { Omitted, InteractiveToken, Other, Unreadable }
internal enum ResumePrincipalLevel { Omitted, LeastPrivilege, HighestAvailable, Other, Unreadable }
internal enum ResumePrincipalContext { Omitted, Match, Conflict, Unreadable }

internal sealed record ResumePrincipalEvidence(bool XmlSinglePrincipal,
    ResumePrincipalUser NativeUser, ResumePrincipalUser XmlUser, bool NativeNoGroup, bool XmlNoGroup,
    ResumePrincipalLogon NativeLogon, ResumePrincipalLogon XmlLogon,
    ResumePrincipalLevel NativeLevel, ResumePrincipalLevel XmlLevel, ResumePrincipalContext Context)
{
    internal static readonly ResumePrincipalEvidence Unreadable = new(false,
        ResumePrincipalUser.Unreadable, ResumePrincipalUser.Unreadable, false, false,
        ResumePrincipalLogon.Unreadable, ResumePrincipalLogon.Unreadable,
        ResumePrincipalLevel.Unreadable, ResumePrincipalLevel.Unreadable, ResumePrincipalContext.Unreadable);

    internal bool Confirms(bool fixture)
    {
        static bool Verified(ResumePrincipalUser user) => user is ResumePrincipalUser.ExactSid or ResumePrincipalUser.ResolvedSid;
        var level = fixture ? ResumePrincipalLevel.LeastPrivilege : ResumePrincipalLevel.HighestAvailable;
        // MS-TSCH SchRpcRegisterTask specifies omitted XML LogonType = InteractiveToken
        // and omitted RunLevel = LeastPrivilege; see
        // https://learn.microsoft.com/en-us/openspecs/windows_protocols/ms-tsch/849c131a-64e4-46ef-b015-9d4c599c5167
        // Accept those defaults only in the disabled inert fixture AND with matching actual
        // typed getters. Production tasks require both security fields explicitly.
        return XmlSinglePrincipal && Verified(NativeUser) && Verified(XmlUser) && NativeNoGroup && XmlNoGroup &&
            NativeLogon == ResumePrincipalLogon.InteractiveToken &&
            (XmlLogon == ResumePrincipalLogon.InteractiveToken || fixture && XmlLogon == ResumePrincipalLogon.Omitted) &&
            NativeLevel == level && (XmlLevel == level || fixture && XmlLevel == ResumePrincipalLevel.Omitted) &&
            Context is ResumePrincipalContext.Match or ResumePrincipalContext.Omitted;
    }

    /// <summary>Compare XML on the same returned task with actual IPrincipal and
    /// IActionCollection properties. Identity translation is supplied by the bounded native worker.
    /// No default or spelling substitution is used for UserId.</summary>
    internal static ResumePrincipalEvidence Inspect(string xml, string? user, string? group, int logon, int level,
        string? principalId, string? actionContext, Func<string?, ResumePrincipalUser> resolve)
    {
        static ResumePrincipalContext ContextOf(string? nativeId, string? nativeContext, string? xmlId, string? xmlContext)
        {
            if (xmlId is not null && !string.Equals(xmlId, nativeId, StringComparison.Ordinal))
                return ResumePrincipalContext.Conflict;
            // IActionCollection.Context, when given, must be the exact Principal.Id.
            // XSD allows the attribute to be absent on the one principal.
            if (!string.IsNullOrEmpty(nativeContext) &&
                (string.IsNullOrEmpty(nativeId) || !string.Equals(nativeContext, nativeId, StringComparison.Ordinal)))
                return ResumePrincipalContext.Conflict;
            if (xmlContext is not null &&
                (string.IsNullOrEmpty(nativeContext) || !string.Equals(xmlContext, nativeContext, StringComparison.Ordinal)))
                return ResumePrincipalContext.Conflict;
            return string.IsNullOrEmpty(nativeContext) ? ResumePrincipalContext.Omitted : ResumePrincipalContext.Match;
        }

        if (string.IsNullOrWhiteSpace(xml) || xml.Length > 65536 || xml.Contains('\uFFFD')) return Unreadable;
        try
        {
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            XElement? Child(XElement? node, string n) => node?.Elements(ns + n).SingleOrDefault();
            using var reader = XmlReader.Create(new StringReader(xml.TrimStart('\uFEFF')),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
            var task = XElement.Load(reader);
            var p = Child(task, "Principals")?.Elements().SingleOrDefault();
            if (task.Name != ns + "Task" || p?.Name != ns + "Principal") return Unreadable;
            var actions = Child(task, "Actions");
            if (actions is null) return Unreadable;
            var xmlLogon = Child(p, "LogonType")?.Value switch
            {
                null => ResumePrincipalLogon.Omitted,
                "InteractiveToken" => ResumePrincipalLogon.InteractiveToken,
                _ => ResumePrincipalLogon.Other
            };
            var xmlLevel = Child(p, "RunLevel")?.Value switch
            {
                null => ResumePrincipalLevel.Omitted,
                "LeastPrivilege" => ResumePrincipalLevel.LeastPrivilege,
                "HighestAvailable" => ResumePrincipalLevel.HighestAvailable,
                _ => ResumePrincipalLevel.Other
            };
            return new(true, resolve(user), resolve(Child(p, "UserId")?.Value), string.IsNullOrEmpty(group),
                Child(p, "GroupId") is null,
                logon == 3 ? ResumePrincipalLogon.InteractiveToken : ResumePrincipalLogon.Other, xmlLogon,
                level switch { 0 => ResumePrincipalLevel.LeastPrivilege, 1 => ResumePrincipalLevel.HighestAvailable, _ => ResumePrincipalLevel.Other },
                xmlLevel, ContextOf(principalId, actionContext, p.Attribute("id")?.Value, actions.Attribute("Context")?.Value));
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException) { return Unreadable; }
    }
}

/// <summary>Separate production-only exact logon user proof. No default trigger user:
/// a missing identifier means a wider trigger, not this user's explicit continuation.</summary>
internal sealed record ResumeTriggerEvidence(bool NativeSingleEnabledLogon, ResumePrincipalUser NativeUser,
    bool XmlSingleEnabledLogon, ResumePrincipalUser XmlUser)
{
    internal bool Confirms => NativeSingleEnabledLogon && XmlSingleEnabledLogon &&
        NativeUser is ResumePrincipalUser.ExactSid or ResumePrincipalUser.ResolvedSid &&
        XmlUser is ResumePrincipalUser.ExactSid or ResumePrincipalUser.ResolvedSid;

    internal static ResumeTriggerEvidence Inspect(string xml, bool nativeSingleEnabledLogon,
        string? nativeUser, Func<string?, ResumePrincipalUser> resolve)
    {
        if (string.IsNullOrWhiteSpace(xml) || xml.Length > 65536 || xml.Contains('\uFFFD'))
            return new(false, ResumePrincipalUser.Unreadable, false, ResumePrincipalUser.Unreadable);
        var native = nativeSingleEnabledLogon ? resolve(nativeUser) : ResumePrincipalUser.Unreadable;
        try
        {
            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            XElement? Child(XElement? node, string n) => node?.Elements(ns + n).SingleOrDefault();
            using var reader = XmlReader.Create(new StringReader(xml.TrimStart('\uFEFF')),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
            var task = XElement.Load(reader);
            var trigger = Child(task, "Triggers")?.Elements().SingleOrDefault();
            bool xmlLogon = task.Name == ns + "Task" && trigger?.Name == ns + "LogonTrigger" &&
                Child(trigger, "Enabled")?.Value is null or "true" or "1" &&
                Child(trigger, "Repetition") is null;
            return new(nativeSingleEnabledLogon, native, xmlLogon,
                xmlLogon ? resolve(Child(trigger, "UserId")?.Value) : ResumePrincipalUser.Unreadable);
        }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException)
        { return new(nativeSingleEnabledLogon, native, false, ResumePrincipalUser.Unreadable); }
    }
}
