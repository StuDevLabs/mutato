#!/usr/bin/env python3
"""E29 extension — mechanical xunit→TUnit port of Polly.Core.Tests.

Copies test/Polly.Core.Tests/**/*.cs into test/Polly.Core.TUnitTests with:
  [Fact]→[Test], [Theory]→[Test], [InlineData(→[Arguments(, [MemberData(→[MethodDataSource(
  FsCheck [Property] methods + the Arbitraries class removed (brace-balanced)
  ITestOutputHelper ctor params replaced with a NullTestOutput local
plus shim files (Assert / TheoryData / ITestOutputHelper / TestCancellation) and a csproj.
Tricky files that still fail to compile are dropped by the build loop, not here.
"""
import re, sys
from pathlib import Path

polly = Path(sys.argv[1]).resolve()
src = polly / "test/Polly.Core.Tests"
dst = polly / "test/Polly.Core.TUnitTests"

def strip_block(text: str, start_idx: int) -> str:
    """Remove text from start_idx through the end of the brace-balanced block that
    begins at the first '{' at/after start_idx."""
    i = text.index("{", start_idx)
    depth = 0
    for j in range(i, len(text)):
        if text[j] == "{": depth += 1
        elif text[j] == "}":
            depth -= 1
            if depth == 0:
                return text[:start_idx] + text[j + 1:]
    raise ValueError("unbalanced braces")

def remove_attributed_methods(text: str, attr_marker: str) -> str:
    while True:
        k = text.find(attr_marker)
        if k < 0: return text
        line_start = text.rfind("\n", 0, k) + 1
        text = strip_block(text, line_start)

def remove_type(text: str, decl_regex: str) -> str:
    m = re.search(decl_regex, text)
    if not m: return text
    return strip_block(text, m.start())

def transform(text: str) -> str:
    text = re.sub(r"^using FsCheck.*\n", "", text, flags=re.M)
    if "[FsCheck.Xunit.Property" in text:
        text = remove_attributed_methods(text, "[FsCheck.Xunit.Property")
        text = remove_type(text, r"^[ \t]*(?:private|internal|public)?[ \t]*(?:static[ \t]+)?class Arbitraries", )
    # TUnit's generator cannot host tests in STATIC classes (xunit can) — de-static them.
    text = re.sub(r"\bpublic static class (\w+Tests)\b", r"public class \1", text)
    text = text.replace("[Fact]", "[Test]").replace("[Theory]", "[Test]")
    text = text.replace("[InlineData(", "[Arguments(")
    text = text.replace("[MemberData(", "[MethodDataSource(")
    # ITestOutputHelper ctor param -> parameterless ctor + null-output local.
    text = re.sub(
        r"\(ITestOutputHelper (\w+)\)(\s*)\{",
        lambda m: f"(){m.group(2)}{{{m.group(2)}    ITestOutputHelper {m.group(1)} = new NullTestOutput();",
        text)
    return text

count = 0
for f in src.rglob("*.cs"):
    if "/obj/" in str(f) or "/bin/" in str(f): continue
    rel = f.relative_to(src)
    out = dst / rel
    out.parent.mkdir(parents=True, exist_ok=True)
    out.write_text(transform(f.read_text()))
    count += 1
print(f"ported {count} files -> {dst}")

(dst / "XunitShims.cs").write_text('''// xunit compatibility shims for the TUnit port (E29 spike extension).
#pragma warning disable
namespace Polly
{
    internal static class TestCancellation
    {
        public static CancellationToken Token => CancellationToken.None;
    }
}

namespace Polly.Core.Tests
{
    internal interface ITestOutputHelper { void WriteLine(string message); }

    internal sealed class NullTestOutput : ITestOutputHelper { public void WriteLine(string message) { } }

    internal sealed class XunitShimException : Exception
    {
        public XunitShimException(string message, Exception? inner = null) : base(message, inner) { }
    }

    /// <summary>Minimal xunit Assert (exact-type Throws semantics, like xunit).</summary>
    internal static class Assert
    {
        public static T Throws<T>(Action testCode) where T : Exception
        {
            try { testCode(); }
            catch (Exception ex)
            {
                if (ex.GetType() == typeof(T)) return (T)ex;
                throw new XunitShimException($"Assert.Throws expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}", ex);
            }
            throw new XunitShimException($"Assert.Throws expected {typeof(T).Name}, but no exception was thrown");
        }

        public static T Throws<T>(Func<object?> testCode) where T : Exception => Throws<T>(() => { _ = testCode(); });

        public static async Task<T> ThrowsAsync<T>(Func<Task> testCode) where T : Exception
        {
            try { await testCode(); }
            catch (Exception ex)
            {
                if (ex.GetType() == typeof(T)) return (T)ex;
                throw new XunitShimException($"Assert.ThrowsAsync expected {typeof(T).Name}, got {ex.GetType().Name}: {ex.Message}", ex);
            }
            throw new XunitShimException($"Assert.ThrowsAsync expected {typeof(T).Name}, but no exception was thrown");
        }

        public static async Task<T> ThrowsAnyAsync<T>(Func<Task> testCode) where T : Exception
        {
            try { await testCode(); }
            catch (T ex) { return ex; }
            throw new XunitShimException($"Assert.ThrowsAnyAsync expected {typeof(T).Name}, but no exception was thrown");
        }

        public static void True(bool condition, string? message = null)
        { if (!condition) throw new XunitShimException(message ?? "Assert.True failed"); }

        public static void False(bool condition)
        { if (condition) throw new XunitShimException("Assert.False failed"); }

        public static void Equal<T>(T expected, T actual)
        { if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new XunitShimException($"Assert.Equal failed: expected {expected}, got {actual}"); }

        public static T IsType<T>(object? value)
        {
            if (value is T t && value.GetType() == typeof(T)) return t;
            throw new XunitShimException($"Assert.IsType expected {typeof(T).Name}, got {value?.GetType().Name ?? "null"}");
        }

        public static void Same(object? expected, object? actual)
        { if (!ReferenceEquals(expected, actual)) throw new XunitShimException("Assert.Same failed"); }

        public static void NotSame(object? expected, object? actual)
        { if (ReferenceEquals(expected, actual)) throw new XunitShimException("Assert.NotSame failed"); }
    }

    /// <summary>xunit TheoryData shims as tuple lists, compatible with [MethodDataSource].</summary>
    public class TheoryData<T1> : List<T1> { }
    public class TheoryData<T1, T2> : List<(T1, T2)> { public void Add(T1 a, T2 b) => base.Add((a, b)); }
    public class TheoryData<T1, T2, T3> : List<(T1, T2, T3)> { public void Add(T1 a, T2 b, T3 c) => base.Add((a, b, c)); }
    public class TheoryData<T1, T2, T3, T4> : List<(T1, T2, T3, T4)> { public void Add(T1 a, T2 b, T3 c, T4 d) => base.Add((a, b, c, d)); }
}
''')

(dst / "Polly.Core.TUnitTests.csproj").write_text('''<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <!-- Library, not Test: Polly's eng/Test.targets would inject xunit packages/usings. -->
    <ProjectType>Library</ProjectType>
    <OutputType>Exe</OutputType>
    <Nullable>enable</Nullable>
    <IsPackable>false</IsPackable>
    <UsePublicApiAnalyzers>false</UsePublicApiAnalyzers>
    <!-- Mechanically ported spike code: keep the compiler honest, mute style noise.
         CS8002: Mutator.Testing is unsigned (Core CLR does not enforce). -->
    <TreatWarningsAsErrors>false</TreatWarningsAsErrors>
    <RunAnalyzers>false</RunAnalyzers>
    <EnableNETAnalyzers>false</EnableNETAnalyzers>
    <NoWarn>$(NoWarn);CS8002;CS1998;CS0618;CS8618;CS8602;CS8604;CS8625;CS0219</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="TUnit" />
    <PackageReference Include="Shouldly" />
    <PackageReference Include="NSubstitute" />
    <PackageReference Include="Microsoft.Bcl.TimeProvider" />
    <PackageReference Include="Microsoft.Extensions.TimeProvider.Testing" />
    <PackageReference Include="Polly.Contrib.WaitAndRetry" />
  </ItemGroup>
  <ItemGroup>
    <ProjectReference Include="..\\..\\src\\Polly.Core\\Polly.Core.csproj" />
    <ProjectReference Include="..\\..\\src\\Polly.Testing\\Polly.Testing.csproj" />
    <ProjectReference Include="..\\Polly.TestUtils\\Polly.TestUtils.csproj" />
    <ProjectReference Include="..\\..\\..\\..\\src\\Mutator.Testing\\Mutator.Testing.csproj" />
  </ItemGroup>
  <ItemGroup>
    <Using Include="Shouldly" />
    <Using Include="TUnit.Core" />
    <Using Include="Polly.Core.Tests.Helpers" />
    <Using Include="Polly.TestUtils" />
  </ItemGroup>
</Project>
''')
print("wrote shims + csproj")
