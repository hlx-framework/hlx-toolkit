namespace HLX.App.ViewModels.Detail;

public sealed class EnumConstructItem
{
    public string Name { get; }
    public IReadOnlyList<TypeLinkItem> ParamTypes { get; }

    public EnumConstructItem(
        HlEnumConstruct construct,
        HlModule module,
        TypeNameResolver resolver,
        Action<int> navigate)
    {
        Name = construct.Name;
        ParamTypes = construct.ParamTypes
            .Select((ti, i) =>
            {
                // v7 carries the constructor parameter names; older bytecode only
                // has types, so fall back to a positional label.
                int ni = i < construct.ParamNames.Length ? construct.ParamNames[i] : -1;
                string label = (uint)ni < (uint)module.Strings.Length
                    ? module.Strings[ni]
                    : $"arg{i}";
                return new TypeLinkItem(label, ti, resolver, navigate);
            })
            .ToList();
    }
}
