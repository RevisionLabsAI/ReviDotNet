// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Testing;
using ReviDotNet.Analyzers;
using ReviDotNet.Tests.Analyzers;
using Xunit;

namespace ReviDotNet.Tests.Analyzers
{
    /// <summary>
    /// Tests for <see cref="PromptMetadataSchemaAnalyzer"/> (REVI030/REVI031).
    /// </summary>
    public sealed class PromptMetadataSchemaAnalyzerTests
    {
        [Fact]
        public async Task ReportsError_OnEmptyInformationName()
        {
            string code = "class C { void M() {} }";
            (string path, string content)[] files =
            {
                ("RConfigs/Prompts/Sample.pmt", @"[[information]]
name = 
version = 1

[[_system]]
You are a test
")
            };

            DiagnosticResult expected = DiagnosticResult.CompilerError(PromptMetadataSchemaAnalyzer.DiagnosticId)
                .WithSpan("RConfigs/Prompts/Sample.pmt", 2, 1, 2, 1)
                .WithArguments("key", "information.name");

            await AnalyzerTestHelper.RunAsync<PromptMetadataSchemaAnalyzer>(code, files, expected);
        }

        [Fact]
        public async Task ReportsError_OnInvalidGuidanceSchemaType()
        {
            string code = "class C { void M() {} }";
            (string path, string content)[] files =
            {
                ("RConfigs/Prompts/Sample2.pmt", @"[[information]]
name = ok

[[settings]]
guidance-schema-type = nope

[[_system]]
sys
[[_instruction]]
instr
")
            };

            DiagnosticResult expected = DiagnosticResult.CompilerError(PromptMetadataSchemaAnalyzer.DiagnosticId)
                .WithSpan("RConfigs/Prompts/Sample2.pmt", 5, 1, 5, 1)
                .WithArguments("nope", "settings.guidance-schema-type", "disabled, default, defer, regex-manual, regex-auto, regex, json-manual, json-auto, json, gnbf-manual, gnbf-auto, gbnf");

            await AnalyzerTestHelper.RunAsync<PromptMetadataSchemaAnalyzer>(code, files, expected);
        }

        // D105: the runtime-accepted bare aliases (and `defer`) must NOT trip the analyzer.
        [Theory]
        [InlineData("json")]
        [InlineData("regex")]
        [InlineData("gbnf")]
        [InlineData("defer")]
        public async Task NoDiagnostic_OnBareGuidanceAliases(string value)
        {
            string code = "class C { void M() {} }";
            (string path, string content)[] files =
            {
                ("RConfigs/Prompts/Alias.pmt", $@"[[information]]
name = ok

[[settings]]
guidance-schema-type = {value}

[[_system]]
sys
[[_instruction]]
instr
")
            };

            await AnalyzerTestHelper.RunAsync<PromptMetadataSchemaAnalyzer>(code, files);
        }

        [Fact]
        public async Task ReportsWarning_OnOutOfRangeTemperature()
        {
            string code = "class C { void M() {} }";
            (string path, string content)[] files =
            {
                ("RConfigs/Prompts/Sample3.pmt", @"[[information]]
name = ok

[[tuning]]
temperature = 3.5

[[_system]]
sys
[[_instruction]]
instr
")
            };

            DiagnosticResult expected = DiagnosticResult.CompilerWarning(PromptMetadataSchemaAnalyzer.AdvisoryId)
                .WithSpan("RConfigs/Prompts/Sample3.pmt", 5, 1, 5, 1)
                .WithArguments("3.5", "tuning.temperature", "[0, 2]");

            await AnalyzerTestHelper.RunAsync<PromptMetadataSchemaAnalyzer>(code, files, expected);
        }

        [Fact]
        public async Task ReportsWarning_OnNegativeTimeout()
        {
            string code = "class C { void M() {} }";
            (string path, string content)[] files =
            {
                ("RConfigs/Prompts/Sample4.pmt", @"[[information]]
name = ok

[[settings]]
timeout = -5

[[_system]]
sys
[[_instruction]]
instr
")
            };

            DiagnosticResult expected = DiagnosticResult.CompilerWarning(PromptMetadataSchemaAnalyzer.AdvisoryId)
                .WithSpan("RConfigs/Prompts/Sample4.pmt", 5, 1, 5, 1)
                .WithArguments("-5", "settings.timeout", ">= 0");

            await AnalyzerTestHelper.RunAsync<PromptMetadataSchemaAnalyzer>(code, files, expected);
        }

        [Fact]
        public async Task ReportsWarning_OnUnknownKey()
        {
            string code = "class C { void M() {} }";
            (string path, string content)[] files =
            {
                ("RConfigs/Prompts/Sample5.pmt", @"[[information]]
name = ok

[[settings]]
unknown-key = value

[[_system]]
sys
[[_instruction]]
instr
")
            };

            DiagnosticResult expected = DiagnosticResult.CompilerWarning(PromptMetadataSchemaAnalyzer.AdvisoryId)
                .WithSpan("RConfigs/Prompts/Sample5.pmt", 5, 1, 5, 1)
                .WithArguments("unknown-key", "settings");

            await AnalyzerTestHelper.RunAsync<PromptMetadataSchemaAnalyzer>(code, files, expected);
        }

        [Fact]
        public async Task NoDiagnostic_OnValidMetadata()
        {
            string code = "class C { void M() {} }";
            (string path, string content)[] files =
            {
                ("RConfigs/Prompts/Ok.pmt", @"[[information]]
name = ok
version = 1

[[settings]]
guidance-schema-type = defer

[[tuning]]
temperature = 1.0

[[_system]]
You are fine.
[[_instruction]]
Proceed normally.
")
            };

            await AnalyzerTestHelper.RunAsync<PromptMetadataSchemaAnalyzer>(code, files);
        }

        [Fact]
        public async Task NoDiagnostic_OnDateCreatedAndDateUpdatedMetadata()
        {
            string code = "class C { void M() {} }";
            (string path, string content)[] files =
            {
                ("RConfigs/Prompts/Dated.pmt", @"[[information]]
name = dated-prompt
version = 2
date-created = 9/28/2026
date-updated = 12/25/2026

[[_system]]
You are fine.
[[_instruction]]
Proceed normally.
")
            };

            await AnalyzerTestHelper.RunAsync<PromptMetadataSchemaAnalyzer>(code, files);

            Dictionary<string, string> parsed = Revi.RConfigParser.ReadEmbedded(files[0].content);
            Revi.Prompt prompt = Revi.Prompt.ToObject(parsed);
            Assert.Equal("9/28/2026", prompt.DateCreated);
            Assert.Equal("12/25/2026", prompt.DateUpdated);
        }

        // T11: guidance-schema-type = default is the skip sentinel — warn and steer to defer/disabled.
        [Fact]
        public async Task Warns_OnGuidanceSchemaTypeDefault()
        {
            string code = "class C { void M() {} }";
            (string path, string content)[] files =
            {
                ("RConfigs/Prompts/Sample.pmt", @"[[information]]
name = ok
[[settings]]
guidance-schema-type = default
[[_system]]
sys
")
            };

            DiagnosticResult expected = new DiagnosticResult(PromptMetadataSchemaAnalyzer.AdvisoryId, DiagnosticSeverity.Warning)
                .WithSpan("RConfigs/Prompts/Sample.pmt", 4, 1, 4, 1)
                .WithArguments("default");

            await AnalyzerTestHelper.RunAsync<PromptMetadataSchemaAnalyzer>(code, files, expected);
        }
    }
}
