#include <compiler/GS2Context.h>
#include <cassert>
#include <cstring>

int main()
{
    GS2Context context;
    auto result = context.compile("join(\"zebra\"); function onCreated() { join(\"alpha\"); join(\"zebra\"); this.join(\"member\"); }");
    assert(result.success && result.errors.empty() && result.bytecode.length());
    assert((result.joinedClasses == std::set<std::string>{"alpha", "member", "zebra"}));
    auto failed = context.compile("function {");
    assert(!failed.success && !failed.errors.empty() && failed.joinedClasses.empty());
    assert(failed.errors.front().level() == ErrorLevel::E_ERROR);
    auto next = context.compile("echo(\"next\");");
    assert(next.success && next.joinedClasses.empty());
    assert(result.joinedClasses.size() == 3 && result.bytecode.length());
    auto header = gs2compiler_native::compile_code("join(\"header\");", "weapon", "test");
    assert(header.Success && header.ByteCodeSize && header.JoinedClassesCount == 1);
    assert(std::strcmp(header.JoinedClasses[0], "header") == 0);
    gs2compiler_native::free_response(&header);
    auto error = gs2compiler_native::compile_code_no_header("function {");
    assert(!error.Success && error.ErrMsg && !error.ByteCode && !error.JoinedClassesCount);
    gs2compiler_native::free_response(&error);
    auto exception = gs2compiler_native::compile_code_no_header("function test() { goto missing; }");
    assert(!exception.Success && exception.ErrMsg && std::strstr(exception.ErrMsg, "goto to undefined label"));
    gs2compiler_native::free_response(&exception);
    const char* gs1Script = "//#CLIENTSIDE\nif(created){messageHey;}";
    auto gs1 = gs2compiler_native::compile_gs1_code_no_header(gs1Script);
    auto gs1Spaced = gs2compiler_native::compile_gs1_code_no_header("//#CLIENTSIDE\nif(created){message Hey;}");
    assert(gs1.Success && gs1.ByteCode && gs1.ByteCodeSize);
    assert(gs1Spaced.Success && gs1.ByteCodeSize == gs1Spaced.ByteCodeSize);
    assert(std::memcmp(gs1.ByteCode, gs1Spaced.ByteCode, gs1.ByteCodeSize) == 0);
    auto gs2Spaced = gs2compiler_native::compile_code_no_header("//#CLIENTSIDE\nif(created){message Hey;}");
    assert(!gs2Spaced.Success && gs2Spaced.ErrMsg);
    gs2compiler_native::free_response(&gs2Spaced);
    auto gs1Header = gs2compiler_native::compile_gs1_code(gs1Script, "weapon", "gs1test");
    const char* info = "weapon,gs1test,0,";
    auto infoSize = std::strlen(info);
    assert(gs1Header.Success && gs1Header.ByteCodeSize == 3 + infoSize + gs1.ByteCodeSize);
    assert(gs1Header.ByteCode[0] == 0xAC && gs1Header.ByteCode[1] == 0 && gs1Header.ByteCode[2] == infoSize);
    assert(std::memcmp(gs1Header.ByteCode + 3, info, infoSize) == 0);
    assert(std::memcmp(gs1Header.ByteCode + 3 + infoSize, gs1.ByteCode, gs1.ByteCodeSize) == 0);
    auto gs1Default = gs2compiler_native::compile_gs1_code(gs1Script, nullptr, nullptr);
    auto gs1Explicit = gs2compiler_native::compile_gs1_code(gs1Script, "weapon", "npc");
    assert(gs1Default.Success && gs1Explicit.Success && gs1Default.ByteCodeSize == gs1Explicit.ByteCodeSize);
    assert(std::memcmp(gs1Default.ByteCode, gs1Explicit.ByteCode, gs1Default.ByteCodeSize) == 0);
    auto gs1Error = gs2compiler_native::compile_gs1_code_no_header("function {");
    assert(!gs1Error.Success && gs1Error.ErrMsg && !gs1Error.ByteCode && !gs1Error.JoinedClassesCount);
    gs2compiler_native::free_response(&gs1Error);
    gs2compiler_native::free_response(&gs1Explicit);
    gs2compiler_native::free_response(&gs1Default);
    gs2compiler_native::free_response(&gs1Header);
    gs2compiler_native::free_response(&gs1Spaced);
    gs2compiler_native::free_response(&gs1);
    for (int i = 0; i < 100; ++i)
    {
        auto raw = gs2compiler_native::compile_code_no_header("join(\"native\");");
        assert(raw.Success && raw.JoinedClassesCount == 1);
        assert(std::strcmp(raw.JoinedClasses[0], "native") == 0);
        gs2compiler_native::free_response(&raw);
        assert(!raw.Success && !raw.ByteCode && !raw.JoinedClasses && !raw.JoinedClassesCount);
        gs2compiler_native::free_response(&raw);
    }
}
