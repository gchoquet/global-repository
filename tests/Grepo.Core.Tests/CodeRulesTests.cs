using Grepo.Core.Code;
using Grepo.Core.Store;

namespace Grepo.Core.Tests;

public class CodeRulesTests
{
    [Theory]
    [InlineData("var password = \"hunter2\";", "var password = [redacted];")]
    [InlineData("Host=x;Username=u;Password=s3cret;Database=d", "Host=x;Username=u;Password=[redacted];Database=d")]
    [InlineData("const token = 'ghp_abcdefghijklmnopqrstuvwxyz0123456789';", "const token = [redacted];")]
    [InlineData("key = \"AKIAABCDEFGHIJKLMNOP\"", "key = \"[redacted]\"")]
    [InlineData("public void Login(string password = null)", "public void Login(string password = null)")]   // declaration, not a secret
    [InlineData("def connect(password: str, token: str):", "def connect(password: str, token: str):")]
    [InlineData("var pw = GetPassword(); var password = Read(", "var pw = GetPassword(); var password = Read(")]
    [InlineData("public static double ToPsi(double kpa)", "public static double ToPsi(double kpa)")]
    public void Secret_shaped_strings_redacted(string line, string stored) => Assert.Equal(stored, Redact.Line(line));

    [Theory]
    [InlineData("public static double ToPsi(double kpa, string unit)", 2)]
    [InlineData("public void Run()", 0)]
    [InlineData("void Add(Dictionary<string, int> d)", 1)]
    [InlineData("def get_allocations(self, year, *, region=None):", 4)]
    [InlineData("public int Count { get; }", null)]
    [InlineData("public Foo(int a,", null)]                       // runs past the line: unknown, never guessed
    public void Parameter_count(string sig, int? n) => Assert.Equal(n, CatalogStore.ParamCount(sig));

    [Theory]
    [InlineData(@"D:\R\tests\Lib.Tests\UnitTests.cs", true)]
    [InlineData(@"D:\R\src\Lib\UnitCatalog.cs", false)]
    [InlineData(@"D:\R\app\test_api.py", true)]
    [InlineData(@"D:\R\app\api_test.py", true)]
    [InlineData(@"D:\R\web\anchor.spec.ts", true)]
    [InlineData(@"D:\R\web\latest.ts", false)]
    [InlineData(@"D:\R\Lib.UnitTests\Helpers.cs", true)]
    public void Test_files(string path, bool test) => Assert.Equal(test, CodeLang.IsTest(path));

    [Theory]
    [InlineData(@"D:\R\Migrations\20261125143012_Add.Designer.cs", true)]
    [InlineData(@"D:\R\Migrations\AppDbContextModelSnapshot.cs", true)]
    [InlineData(@"D:\R\Forms\Main.Designer.vb", true)]
    [InlineData(@"D:\R\obj\Generated.g.cs", true)]
    [InlineData(@"D:\R\wwwroot\site.min.js", true)]
    [InlineData(@"D:\R\Migrations\20261125143012_Add.cs", false)]
    [InlineData(@"D:\R\src\Designer.cs", false)]
    public void Generated_files(string path, bool generated) => Assert.Equal(generated, CodeLang.IsGenerated(path));

    [Theory]
    [InlineData("DocxTableReader", new[] { "docx", "table", "read" })]
    [InlineData("read a docx table", new[] { "read", "a", "docx", "table" })]
    [InlineData("ReadingValues", new[] { "read", "value" })]
    [InlineData("Process", new[] { "process" })]
    public void Stems_meet(string text, string[] stems) => Assert.Equal(stems, CodeWords.Stems(text));
}
