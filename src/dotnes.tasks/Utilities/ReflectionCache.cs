using System.Reflection;

namespace dotnes;

class ReflectionCache
{
    readonly Dictionary<string, MethodInfo> _cache = new(StringComparer.Ordinal);
    readonly Dictionary<string, (int argCount, bool hasReturnValue)> _userMethods = new(StringComparer.Ordinal);
    readonly Dictionary<string, int> _ilArgumentCounts = new(StringComparer.Ordinal);
    readonly HashSet<string> _externMethods = new(StringComparer.Ordinal);
    readonly HashSet<string> _wordReturns = new(StringComparer.Ordinal);

    public ReflectionCache()
    {
        foreach (string name in Transpiler.FamiToneControls)
            RegisterExternMethod(Transpiler.FamiToneCallTarget(name), GetMethod(name).GetParameters().Length, hasReturnValue: false);
    }

    public void RegisterWordReturn(string name) => _wordReturns.Add(name);

    public void RegisterUserMethod(string name, int argCount, bool hasReturnValue)
    {
        if (!_ilArgumentCounts.ContainsKey(name))
            _ilArgumentCounts.Add(name, argCount);
        _userMethods[name] = (argCount, hasReturnValue);
    }

    public void RegisterExternMethod(string name, int argCount, bool hasReturnValue)
    {
        RegisterUserMethod(name, argCount, hasReturnValue);
        _externMethods.Add(name);
    }

    public bool IsUserMethod(string name) => _userMethods.ContainsKey(name) && !_externMethods.Contains(name);

    public bool IsExternMethod(string name) => _externMethods.Contains(name);

    public MethodInfo GetMethod(string name)
    {
        if (!_cache.TryGetValue(name, out var method))
        {
            if (name is nameof(NESLib.vram_write))
            {
                //TODO: this isn't great, vram_write() has overloads for string and byte[], just using string here
                _cache[name] = method = typeof(NESLib).GetMethod(name, [typeof(string)]) ??
                    throw new InvalidOperationException($"Unable to find method named '{nameof(NESLib)}.{name}'!");
            }
            else if (name is nameof(NESLib.set_vram_update))
            {
                // set_vram_update has overloads for byte[] and ushort; use byte[] as default
                _cache[name] = method = typeof(NESLib).GetMethod(name, [typeof(byte[])]) ??
                    throw new InvalidOperationException($"Unable to find method named '{nameof(NESLib)}.{name}'!");
            }
            else if (name is nameof(NESLib.vrambuf_put))
            {
                // vrambuf_put has overloads for string and byte[]; use string as default
                _cache[name] = method = typeof(NESLib).GetMethod(name, [typeof(ushort), typeof(string)]) ??
                    throw new InvalidOperationException($"Unable to find method named '{nameof(NESLib)}.{name}'!");
            }
            else if (name is nameof(NESLib.color_emphasis))
            {
                // color_emphasis has overloads for ColorEmphasis and byte; both pass one byte in A
                _cache[name] = method = typeof(NESLib).GetMethod(name, [typeof(ColorEmphasis)]) ??
                    throw new InvalidOperationException($"Unable to find method named '{nameof(NESLib)}.{name}'!");
            }
            else
            {
                _cache[name] = method = typeof(NESLib).GetMethod(name) ??
                    throw new InvalidOperationException($"Unable to find method named '{nameof(NESLib)}.{name}'!");
            }
        }
        return method;
    }

    public int GetNumberOfArguments(string name)
    {
        if (_userMethods.TryGetValue(name, out var info))
            return info.argCount;
        return GetMethod(name).GetParameters().Length;
    }

    public int GetILNumberOfArguments(string name) =>
        _ilArgumentCounts.TryGetValue(name, out int count) ? count : GetNumberOfArguments(name);

    public bool HasReturnValue(string name)
    {
        if (_userMethods.TryGetValue(name, out var info))
            return info.hasReturnValue;
        return GetMethod(name).ReturnType != typeof(void);
    }

    public bool Returns16Bit(string name)
    {
        if (_userMethods.ContainsKey(name))
            return _wordReturns.Contains(name);
        var returnType = GetMethod(name).ReturnType;
        return returnType == typeof(ushort) || returnType == typeof(short) || returnType == typeof(int);
    }

    /// <summary>
    /// Safe version of Returns16Bit that returns false for unknown methods
    /// instead of throwing. Used by DetectWordLocals during pre-scan.
    /// </summary>
    public bool TryReturns16Bit(string name)
    {
        try
        {
            return Returns16Bit(name);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
