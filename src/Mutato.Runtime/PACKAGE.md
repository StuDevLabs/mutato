# Mutato.Runtime

The dependency-free runtime surface (`MutantContext`) that assemblies instrumented by
[Mutato](https://mutato.dev) call into. It targets `netstandard2.0` and is strong-named.

You don't need to reference this package directly. It comes in through
[Mutato.Testing](https://www.nuget.org/packages/Mutato.Testing), and the `mutato` tool
([`dotnet-mutato`](https://www.nuget.org/packages/dotnet-mutato)) compiles the same runtime into
the instrumented assembly as source, so nothing has to be deployed alongside your tests.
