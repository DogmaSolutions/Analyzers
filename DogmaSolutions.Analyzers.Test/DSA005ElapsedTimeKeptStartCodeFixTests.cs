using System.Threading.Tasks;
using Microsoft.CodeAnalysis.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;

// ReSharper disable All

namespace DogmaSolutions.Analyzers.Test;

[TestClass]
public class DSA005ElapsedTimeKeptStartCodeFixTests
{
    private static async Task VerifyAsync(string key, string source, string fixedSource)
    {
        var test = new CSharpCodeFixVerifier<DSA005Analyzer, DSA005CodeFixProvider>.Test();
        test.TestCode = source;
        test.FixedCode = fixedSource;
        test.ReferenceAssemblies = ReferenceAssemblies.Net.Net80;
        test.CodeActionEquivalenceKey = key;
        test.ExpectedDiagnostics.Add(
            CSharpCodeFixVerifier<DSA005Analyzer, DSA005CodeFixProvider>
                .Diagnostic(DSA005Analyzer.DiagnosticId).WithLocation(0));
        await test.RunAsync().ConfigureAwait(false);
    }

    private static async Task VerifyNoFixAsync(string source)
    {
        var diagnostic = CSharpCodeFixVerifier<DSA005Analyzer, DSA005CodeFixProvider>
            .Diagnostic(DSA005Analyzer.DiagnosticId).WithLocation(0);
        var test = new CSharpCodeFixVerifier<DSA005Analyzer, DSA005CodeFixProvider>.Test();
        test.TestCode = source;
        test.FixedCode = source;
        test.ReferenceAssemblies = ReferenceAssemblies.Net.Net80;
        test.CodeActionEquivalenceKey = DSA005Analyzer.DiagnosticId;
        test.ExpectedDiagnostics.Add(diagnostic);
        test.FixedState.ExpectedDiagnostics.Add(diagnostic);
        await test.RunAsync().ConfigureAwait(false);
    }

    private const string KeptStartSource = @"
using System;
using System.Threading;
namespace TestApp
{
    public class Record { public Record(DateTime at) { } }
    public class Poller
    {
        private int _ticks;

        {|#0:public bool Poll(out Record record, CancellationToken token)
        {
            DateTime sessionStart = DateTime.Now;
            record = new Record(sessionStart);
            do
            {
                if (_ticks > 3)
                {
                    return true;
                }

                if (DateTime.Now.Subtract(sessionStart).TotalMilliseconds >= 5000)
                {
                    break;
                }

                Thread.Sleep(50);
            }
            while (!token.IsCancellationRequested);

            return false;
        }|}
    }
}";

    [TestMethod]
    public async Task Stopwatch_IsOffered_WhenTheStartVariableIsAlsoUsedElsewhere_AndKeepsTheWallClockVariable()
    {
        var fixedSource = @"
using System;
using System.Threading;
using System.Diagnostics;
namespace TestApp
{
    public class Record { public Record(DateTime at) { } }
    public class Poller
    {
        private int _ticks;

        public bool Poll(out Record record, CancellationToken token)
        {
            DateTime sessionStart = DateTime.Now;
            var stopwatch = Stopwatch.StartNew();
            record = new Record(sessionStart);
            do
            {
                if (_ticks > 3)
                {
                    return true;
                }

                if (stopwatch.Elapsed.TotalMilliseconds >= 5000)
                {
                    break;
                }

                Thread.Sleep(50);
            }
            while (!token.IsCancellationRequested);

            return false;
        }
    }
}";

        await VerifyAsync(DSA005Analyzer.DiagnosticId + "_Stopwatch", KeptStartSource, fixedSource).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task GetTimestamp_IsOffered_WhenTheStartVariableIsAlsoUsedElsewhere_AndKeepsTheWallClockVariable()
    {
        var fixedSource = @"
using System;
using System.Threading;
using System.Diagnostics;
namespace TestApp
{
    public class Record { public Record(DateTime at) { } }
    public class Poller
    {
        private int _ticks;

        public bool Poll(out Record record, CancellationToken token)
        {
            DateTime sessionStart = DateTime.Now;
            var startTimestamp = Stopwatch.GetTimestamp();
            record = new Record(sessionStart);
            do
            {
                if (_ticks > 3)
                {
                    return true;
                }

                if (Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds >= 5000)
                {
                    break;
                }

                Thread.Sleep(50);
            }
            while (!token.IsCancellationRequested);

            return false;
        }
    }
}";

        await VerifyAsync(DSA005Analyzer.DiagnosticId + "_GetTimestamp", KeptStartSource, fixedSource).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task Stopwatch_ReplacesTheStartVariable_WhenOnlyUsedInSubtractCalls()
    {
        var source = @"
using System;
namespace TestApp
{
    public class Worker
    {
        private void Step() { }

        {|#0:public bool Run()
        {
            var sessionStart = DateTime.Now;
            Step();
            if (DateTime.Now.Subtract(sessionStart).TotalSeconds > 3)
                return false;
            return DateTime.Now.Subtract(sessionStart).TotalSeconds < 1;
        }|}
    }
}";

        var fixedSource = @"
using System;
using System.Diagnostics;
namespace TestApp
{
    public class Worker
    {
        private void Step() { }

        public bool Run()
        {
            var sessionStart = Stopwatch.StartNew();
            Step();
            if (sessionStart.Elapsed.TotalSeconds > 3)
                return false;
            return sessionStart.Elapsed.TotalSeconds < 1;
        }
    }
}";

        await VerifyAsync(DSA005Analyzer.DiagnosticId + "_Stopwatch", source, fixedSource).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task Stopwatch_NameClash_UsesANumberedName()
    {
        var source = KeptStartSource.Replace("private int _ticks;", "private int _ticks;\n        private int stopwatch;").
            Replace("DateTime sessionStart = DateTime.Now;", "DateTime sessionStart = DateTime.Now;\n            var stopwatch = 1;");
        Assert.IsTrue(source.Contains("var stopwatch = 1;"));

        var fixedSource = source.Replace("{|#0:", string.Empty).Replace("|}", string.Empty).
            Replace("var stopwatch = 1;", "var stopwatch = 1;").
            Replace("using System.Threading;", "using System.Threading;\nusing System.Diagnostics;").
            Replace("DateTime sessionStart = DateTime.Now;", "DateTime sessionStart = DateTime.Now;\n            var stopwatch1 = Stopwatch.StartNew();").
            Replace("DateTime.Now.Subtract(sessionStart)", "stopwatch1.Elapsed");

        await VerifyAsync(DSA005Analyzer.DiagnosticId + "_Stopwatch", source, fixedSource).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ExtractFix_IsNotOffered_ForAnIntervalMeasurement()
    {
        // Extracting the readings into a single variable would make the elapsed time always zero.
        await VerifyNoFixAsync(KeptStartSource).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ExtractFix_IsNotOffered_WhenTheReadingsAreSubtractedButNoPairIsRecognized()
    {
        var source = @"
using System;
namespace TestApp
{
    public class Worker
    {
        private void Step() { }

        {|#0:public double Run()
        {
            var a = DateTime.Now;
            Step();
            var b = DateTime.Now;
            return (b - a).TotalSeconds;
        }|}
    }
}";

        await VerifyNoFixAsync(source).ConfigureAwait(false);
    }

    [TestMethod]
    public async Task ExtractFix_IsStillOffered_WhenTheReadingsAreNotSubtracted()
    {
        var source = @"
using System;
namespace TestApp
{
    public class Worker
    {
        private void Log(DateTime at) { }

        {|#0:public void Run()
        {
            Log(DateTime.Now);
            Log(DateTime.Now);
        }|}
    }
}";

        var fixedSource = @"
using System;
namespace TestApp
{
    public class Worker
    {
        private void Log(DateTime at) { }

        public void Run()
        {
            var now = DateTime.Now;
            Log(now);
            Log(now);
        }
    }
}";

        await VerifyAsync(DSA005Analyzer.DiagnosticId, source, fixedSource).ConfigureAwait(false);
    }
}
