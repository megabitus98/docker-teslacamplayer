using System;
using System.Reflection;

namespace TeslaCamPlayer.Tests;

/// <summary>An interface answered by one function: <c>Fake.Of&lt;IService&gt;((method, arguments) => result)</c>.</summary>
public class Fake : DispatchProxy
{
    private Func<string, object[], object> _answer;

    public static T Of<T>(Func<string, object[], object> answer) where T : class
    {
        var proxy = Create<T, Fake>();
        ((Fake)(object)proxy)._answer = answer;
        return proxy;
    }

    protected override object Invoke(MethodInfo method, object[] arguments) => _answer(method!.Name, arguments);
}
