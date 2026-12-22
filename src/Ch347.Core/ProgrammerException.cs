namespace Ch347.Core;

/// <summary>An error with a message key, so the user sees it in their language.</summary>
public class ProgrammerException(string key, params object[] args) : Exception(L.En(key, args))
{
    public string Key { get; } = key;
    public object[] Args { get; } = args;
    public string Localized => L.T(Key, Args);
}
