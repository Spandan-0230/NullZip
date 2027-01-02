// NullZip Explorer context-menu handler.
//
// Clean-room in-proc COM server (IShellExtInit + IContextMenu3) that builds the cascading
// "NullZip" submenu. It intentionally avoids the C/C++ runtime so both x64 and ARM64 DLLs
// can be cross-compiled without an architecture-specific MSVC C++ toolchain.

#include <windows.h>
#include <shlobj.h>
#include <shellapi.h>
#include <stddef.h>

#ifndef CMF_NOVERBS
#define CMF_NOVERBS 0x00000080U
#endif

#ifndef GCS_VERBA
#define GCS_VERBA 0x00000000U
#define GCS_HELPTEXTA 0x00000001U
#define GCS_VALIDATEA 0x00000002U
#define GCS_VERBW 0x00000004U
#define GCS_HELPTEXTW 0x00000005U
#define GCS_VALIDATEW 0x00000006U
#define GCS_UNICODE 0x00000004U
#endif

// ---------------------------------------------------------------------------------------------
// Minimal runtime-free allocation / memory primitives
// ---------------------------------------------------------------------------------------------

// Objects are allocated with HeapAlloc and constructed in place; deletion still frees with HeapFree.
void* __cdecl operator new(size_t, void* where) noexcept
{
    return where;
}

void __cdecl operator delete(void* pointer) noexcept
{
    if (pointer != nullptr)
    {
        HeapFree(GetProcessHeap(), 0, pointer);
    }
}

void __cdecl operator delete(void* pointer, size_t) noexcept
{
    if (pointer != nullptr)
    {
        HeapFree(GetProcessHeap(), 0, pointer);
    }
}

static HINSTANCE g_hModuleInstance = nullptr;
static volatile LONG g_serverCount = 0;

extern "C" __attribute__((optnone)) void* __cdecl memset(void* destination, int value, size_t count)
{
    auto* bytes = static_cast<unsigned char*>(destination);
    while (count-- > 0)
    {
        *bytes++ = static_cast<unsigned char>(value);
    }
    return destination;
}

extern "C" __attribute__((optnone)) void* __cdecl memcpy(void* destination, const void* source, size_t count)
{
    auto* dst = static_cast<unsigned char*>(destination);
    auto* src = static_cast<const unsigned char*>(source);
    while (count-- > 0)
    {
        *dst++ = *src++;
    }
    return destination;
}

extern "C" __attribute__((optnone)) int __cdecl memcmp(const void* left, const void* right, size_t count)
{
    auto* a = static_cast<const unsigned char*>(left);
    auto* b = static_cast<const unsigned char*>(right);
    while (count-- > 0)
    {
        if (*a != *b)
        {
            return static_cast<int>(*a) - static_cast<int>(*b);
        }
        ++a;
        ++b;
    }
    return 0;
}

extern "C" __attribute__((optnone)) void* __cdecl memmove(void* destination, const void* source, size_t count)
{
    auto* dst = static_cast<unsigned char*>(destination);
    auto* src = static_cast<const unsigned char*>(source);
    if (dst < src)
    {
        while (count-- > 0)
        {
            *dst++ = *src++;
        }
    }
    else if (dst > src)
    {
        dst += count;
        src += count;
        while (count-- > 0)
        {
            *--dst = *--src;
        }
    }
    return destination;
}

// ---------------------------------------------------------------------------------------------
// Constants and small string/path helpers
// ---------------------------------------------------------------------------------------------

namespace
{
    const GUID kClsid = {0x7e3b9c4a, 0x2f8d, 0x4c61, {0x9a, 0x57, 0x6d, 0x1e, 0x0b, 0x4f, 0x2c, 0x83}};

    // Interface identifiers are spelled out here so the DLL has no dependency on uuid.lib.
    const GUID kIidUnknown = {0x00000000, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
    const GUID kIidClassFactory = {0x00000001, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
    const GUID kIidShellExtInit = {0x000214e8, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
    const GUID kIidContextMenu = {0x000214e4, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
    const GUID kIidContextMenu2 = {0x000214f4, 0x0000, 0x0000, {0xc0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46}};
    const GUID kIidContextMenu3 = {0xbcfce0a0, 0xec17, 0x11d0, {0x8d, 0x10, 0x00, 0xa0, 0xc9, 0x0f, 0x27, 0x19}};

    bool GuidEquals(REFGUID left, REFGUID right)
    {
        return left.Data1 == right.Data1 &&
               left.Data2 == right.Data2 &&
               left.Data3 == right.Data3 &&
               memcmp(left.Data4, right.Data4, sizeof(left.Data4)) == 0;
    }

    // Keeps large path buffers off the stack; functions stay well under one page of stack use.
    struct HeapChars
    {
        wchar_t* ptr;

        explicit HeapChars(size_t count)
            : ptr(static_cast<wchar_t*>(HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, count * sizeof(wchar_t))))
        {
        }

        ~HeapChars()
        {
            if (ptr != nullptr)
            {
                HeapFree(GetProcessHeap(), 0, ptr);
            }
        }

        HeapChars(const HeapChars&) = delete;
        HeapChars& operator=(const HeapChars&) = delete;
    };

    constexpr size_t kMaxPathChars = 32768;
    constexpr size_t kMaxCommandLineChars = 32768;
    constexpr size_t kNameCap = 260;   // 259-character Windows file name plus terminator
    constexpr size_t kLabelCap = 640;  // Longest menu label including '&' escaping
    constexpr size_t kMagicScanLimit = 16 * 1024 * 1024;
    constexpr UINT kMaxSelectedPaths = 4096;

    const unsigned char kSevenZipMagic[6] = {0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C};

    // Command offsets relative to idCmdFirst. Offset 0 is the top-level popup item.
    enum CommandOffset : UINT
    {
        kCmdOpen = 1,
        kCmdExtract = 2,
        kCmdExtractHere = 3,
        kCmdExtractTo = 4,
        kCmdAddArchive = 5,
        kCmdAddArchiveEmail = 6,
        kCmdQuick7z = 7,
        kCmdQuick7zEmail = 8,
        kCmdQuickZip = 9,
        kCmdQuickZipEmail = 10,
        kCmdCrcSubmenu = 11,
        kCmdChecksumBase = 20,
        kCmdChecksumAll = 29,
        kCommandCount = 30
    };

    struct ChecksumCommand
    {
        const wchar_t* id;
        const wchar_t* label;
    };

    const ChecksumCommand kChecksumCommands[] = {
        {L"crc32", L"CRC-32"},
        {L"crc64", L"CRC-64"},
        {L"xxh64", L"XXH64"},
        {L"blake3", L"BLAKE3"},
        {L"blake2sp", L"BLAKE2sp"},
        {L"sha256", L"SHA-256"},
        {L"sha512", L"SHA-512"},
        {L"sha384", L"SHA-384"},
        {L"sha1", L"SHA-1"},
    };
    constexpr UINT kChecksumCommandCount = static_cast<UINT>(sizeof(kChecksumCommands) / sizeof(kChecksumCommands[0]));

    static_assert(kCmdChecksumBase + 9 == kCmdChecksumAll, "Checksum command range must stay contiguous");

    const wchar_t* const kCompoundArchiveSuffixes[] = {
        L".tar.gz", L".tar.bz2", L".tar.xz", L".tar.zst", L".tar.lz",
        L".tgz", L".tbz2", L".tbz", L".txz", L".tzst"
    };

    const wchar_t* const kArchiveSuffixes[] = {
        L".7z", L".zip", L".rar", L".tar", L".tar.gz", L".tgz",
        L".tar.bz2", L".tbz2", L".tbz", L".tar.xz", L".txz",
        L".tar.zst", L".tzst", L".tar.lz", L".gz", L".bz2", L".xz",
        L".zst", L".lz", L".arj", L".arc", L".ace", L".lzh", L".lha",
        L".cab", L".iso", L".xar", L".cpio", L".ar", L".jar", L".apk",
        L".nupkg", L".docx", L".xlsx", L".pptx", L".epub"
    };

    size_t WLen(const wchar_t* text)
    {
        size_t length = 0;
        if (text != nullptr)
        {
            while (text[length] != 0)
            {
                ++length;
            }
        }
        return length;
    }

    wchar_t FoldAscii(wchar_t ch)
    {
        return (ch >= L'A' && ch <= L'Z') ? static_cast<wchar_t>(ch - L'A' + L'a') : ch;
    }

    bool IsSlash(wchar_t ch)
    {
        return ch == L'\\' || ch == L'/';
    }

    bool IsDigit(wchar_t ch)
    {
        return ch >= L'0' && ch <= L'9';
    }

    bool EndsWithNoCase(const wchar_t* text, size_t textLength, const wchar_t* suffix)
    {
        const size_t suffixLength = WLen(suffix);
        if (suffixLength > textLength)
        {
            return false;
        }
        const size_t start = textLength - suffixLength;
        for (size_t i = 0; i < suffixLength; ++i)
        {
            if (FoldAscii(text[start + i]) != FoldAscii(suffix[i]))
            {
                return false;
            }
        }
        return true;
    }

    bool CopyRange(wchar_t* output, size_t capacity, const wchar_t* source, size_t length)
    {
        if (capacity == 0 || length + 1 > capacity)
        {
            return false;
        }
        for (size_t i = 0; i < length; ++i)
        {
            output[i] = source[i];
        }
        output[length] = 0;
        return true;
    }

    // Returns the length of the root prefix: 3 for "C:\", the share end for UNC roots, else 0.
    size_t RootLength(const wchar_t* path, size_t length)
    {
        if (length >= 3 && path[1] == L':' && IsSlash(path[2]))
        {
            return 3;
        }
        if (length >= 2 && path[0] == L'\\' && path[1] == L'\\')
        {
            size_t index = 2;
            while (index < length && !IsSlash(path[index]))
            {
                ++index;
            }
            if (index < length)
            {
                ++index;
                while (index < length && !IsSlash(path[index]))
                {
                    ++index;
                }
            }
            return index;
        }
        return 0;
    }

    size_t TrimmedPathLength(const wchar_t* path, size_t length)
    {
        if (length == 0)
        {
            return 0;
        }
        const size_t root = RootLength(path, length);
        const bool driveRoot = root == 3 && path[1] == L':';
        const size_t minimum = driveRoot ? 3 : root;
        while (length > minimum && IsSlash(path[length - 1]))
        {
            --length;
        }
        return length;
    }

    bool PathEqualsNoCase(const wchar_t* left, const wchar_t* right)
    {
        const size_t leftLength = TrimmedPathLength(left, WLen(left));
        const size_t rightLength = TrimmedPathLength(right, WLen(right));
        if (leftLength != rightLength)
        {
            return false;
        }
        for (size_t i = 0; i < leftLength; ++i)
        {
            if (FoldAscii(left[i]) != FoldAscii(right[i]))
            {
                return false;
            }
        }
        return true;
    }

    bool IsDirectoryPath(const wchar_t* path)
    {
        const size_t length = WLen(path);
        if (length > 0 && IsSlash(path[length - 1]))
        {
            return true;
        }
        const DWORD attributes = GetFileAttributesW(path);
        return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) != 0;
    }

    bool FileExistsPath(const wchar_t* path)
    {
        const DWORD attributes = GetFileAttributesW(path);
        return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY) == 0;
    }

    bool GetLeafName(const wchar_t* path, wchar_t* output, size_t capacity)
    {
        const size_t length = TrimmedPathLength(path, WLen(path));
        if (length == 0)
        {
            return false;
        }
        if (length == 3 && path[1] == L':' && IsSlash(path[2]))
        {
            if (capacity < 2)
            {
                return false;
            }
            output[0] = path[0];
            output[1] = 0;
            return true;
        }
        size_t start = length;
        while (start > 0 && !IsSlash(path[start - 1]))
        {
            --start;
        }
        if (start == length)
        {
            return false;
        }
        return CopyRange(output, capacity, path + start, length - start);
    }

    bool GetParentDirectory(const wchar_t* path, wchar_t* output, size_t capacity)
    {
        const size_t length = TrimmedPathLength(path, WLen(path));
        if (length == 0)
        {
            return false;
        }
        const size_t root = RootLength(path, length);
        const bool isUnc = root > 0 && length >= 2 && path[0] == L'\\' && path[1] == L'\\';
        if (root == 3 && path[1] == L':' && length <= 3)
        {
            return CopyRange(output, capacity, path, length);
        }
        if (isUnc && length <= root)
        {
            if (!CopyRange(output, capacity, path, length))
            {
                return false;
            }
            if (length + 1 >= capacity)
            {
                return false;
            }
            output[length] = L'\\';
            output[length + 1] = 0;
            return true;
        }

        size_t slash = length;
        while (slash > 0)
        {
            --slash;
            if (IsSlash(path[slash]))
            {
                break;
            }
        }
        if (slash == 0 && !IsSlash(path[0]))
        {
            return false;
        }
        if (!IsSlash(path[slash]))
        {
            return false;
        }

        size_t parentLength;
        if (slash == 2 && path[1] == L':')
        {
            parentLength = 3;
        }
        else if (slash == 0)
        {
            parentLength = 1;
        }
        else
        {
            parentLength = slash;
        }
        return CopyRange(output, capacity, path, parentLength);
    }

    void StripFinalExtension(wchar_t* name)
    {
        size_t dot = WLen(name);
        while (dot > 0 && name[dot - 1] != L'.')
        {
            --dot;
        }
        if (dot > 0 && dot - 1 > 0)
        {
            name[dot - 1] = 0;
        }
    }

    bool IsSplitArchiveName(const wchar_t* leaf, size_t length)
    {
        size_t digits = 0;
        size_t index = length;
        while (index > 0 && IsDigit(leaf[index - 1]))
        {
            --index;
            ++digits;
        }
        if (digits < 3 || index == 0 || leaf[index - 1] != L'.')
        {
            return false;
        }
        const size_t prefixLength = index - 1;
        return EndsWithNoCase(leaf, prefixLength, L".7z") || EndsWithNoCase(leaf, prefixLength, L".exe");
    }

    bool TryStripSplitSuffix(const wchar_t* leaf, size_t length, size_t* strippedLength)
    {
        size_t digits = 0;
        size_t index = length;
        while (index > 0 && IsDigit(leaf[index - 1]))
        {
            --index;
            ++digits;
        }
        if (digits < 3 || index == 0 || leaf[index - 1] != L'.')
        {
            return false;
        }
        const size_t prefixLength = index - 1;
        if (prefixLength > 3 && EndsWithNoCase(leaf, prefixLength, L".7z"))
        {
            *strippedLength = prefixLength - 3;
            return true;
        }
        if (prefixLength > 4 && EndsWithNoCase(leaf, prefixLength, L".exe"))
        {
            *strippedLength = prefixLength - 4;
            return true;
        }
        return false;
    }

    bool GetExtractFolderName(const wchar_t* archivePath, wchar_t* output, size_t capacity)
    {
        wchar_t leaf[kNameCap];
        if (!GetLeafName(archivePath, leaf, kNameCap))
        {
            return CopyRange(output, capacity, L"extracted", 9);
        }

        size_t length = WLen(leaf);
        size_t stripped = 0;
        if (TryStripSplitSuffix(leaf, length, &stripped))
        {
            length = stripped;
        }
        else
        {
            bool matched = false;
            for (const wchar_t* suffix : kCompoundArchiveSuffixes)
            {
                const size_t suffixLength = WLen(suffix);
                if (length >= suffixLength && EndsWithNoCase(leaf, length, suffix))
                {
                    length -= suffixLength;
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                size_t dot = length;
                while (dot > 0 && leaf[dot - 1] != L'.')
                {
                    --dot;
                }
                if (dot > 0 && dot - 1 > 0)
                {
                    length = dot - 1;
                }
            }
        }

        if (length == 0)
        {
            return CopyRange(output, capacity, L"extracted", 9);
        }
        return CopyRange(output, capacity, leaf, length);
    }

    bool BuildArchiveBaseName(wchar_t** paths, UINT count, wchar_t* output, size_t capacity)
    {
        if (count == 0 || paths == nullptr || paths[0] == nullptr)
        {
            return CopyRange(output, capacity, L"Archive", 7);
        }

        if (count == 1)
        {
            if (IsDirectoryPath(paths[0]))
            {
                if (!GetLeafName(paths[0], output, capacity) || output[0] == 0)
                {
                    return CopyRange(output, capacity, L"Archive", 7);
                }
                return true;
            }

            wchar_t leaf[kNameCap];
            if (!GetLeafName(paths[0], leaf, kNameCap) || leaf[0] == 0)
            {
                return CopyRange(output, capacity, L"Archive", 7);
            }
            StripFinalExtension(leaf);
            if (leaf[0] == 0)
            {
                return CopyRange(output, capacity, L"Archive", 7);
            }
            return CopyRange(output, capacity, leaf, WLen(leaf));
        }

        wchar_t* parent = static_cast<wchar_t*>(HeapAlloc(GetProcessHeap(), 0, kMaxPathChars * sizeof(wchar_t)));
        if (parent == nullptr)
        {
            return CopyRange(output, capacity, L"Archive", 7);
        }
        bool ok = GetParentDirectory(paths[0], parent, kMaxPathChars) &&
                  GetLeafName(parent, output, capacity) &&
                  output[0] != 0;
        HeapFree(GetProcessHeap(), 0, parent);
        if (!ok)
        {
            return CopyRange(output, capacity, L"Archive", 7);
        }
        return true;
    }

    bool BuildQuickArchivePath(wchar_t** paths, UINT count, const wchar_t* format, wchar_t* output, size_t capacity)
    {
        wchar_t baseName[kNameCap];
        if (!BuildArchiveBaseName(paths, count, baseName, kNameCap))
        {
            return false;
        }

        wchar_t* directory = static_cast<wchar_t*>(HeapAlloc(GetProcessHeap(), 0, kMaxPathChars * sizeof(wchar_t)));
        if (directory == nullptr)
        {
            return false;
        }
        const bool haveDirectory = GetParentDirectory(paths[0], directory, kMaxPathChars);
        if (!haveDirectory)
        {
            directory[0] = L'.';
            directory[1] = 0;
        }

        size_t length = WLen(directory);
        bool ok = length + 1 < capacity;
        if (ok)
        {
            for (size_t i = 0; i < length; ++i)
            {
                output[i] = directory[i];
            }
        }
        if (ok && length > 0 && !IsSlash(output[length - 1]))
        {
            if (length + 1 >= capacity)
            {
                ok = false;
            }
            else
            {
                output[length++] = L'\\';
            }
        }
        const size_t baseLength = WLen(baseName);
        const size_t formatLength = WLen(format);
        if (ok && length + baseLength + 1 + formatLength + 1 > capacity)
        {
            ok = false;
        }
        if (ok)
        {
            for (size_t i = 0; i < baseLength; ++i)
            {
                output[length++] = baseName[i];
            }
            output[length++] = L'.';
            for (size_t i = 0; i < formatLength; ++i)
            {
                output[length++] = FoldAscii(format[i]);
            }
            output[length] = 0;
        }
        HeapFree(GetProcessHeap(), 0, directory);
        return ok;
    }

    bool QuickTargetConflicts(wchar_t** paths, UINT count, const wchar_t* format)
    {
        wchar_t* target = static_cast<wchar_t*>(HeapAlloc(GetProcessHeap(), 0, kMaxPathChars * sizeof(wchar_t)));
        if (target == nullptr)
        {
            return true;
        }
        const bool ok = BuildQuickArchivePath(paths, count, format, target, kMaxPathChars);
        bool conflicts = !ok;
        if (ok)
        {
            for (UINT i = 0; i < count; ++i)
            {
                if (paths[i] != nullptr && PathEqualsNoCase(target, paths[i]))
                {
                    conflicts = true;
                    break;
                }
            }
        }
        HeapFree(GetProcessHeap(), 0, target);
        return conflicts;
    }

    bool FileHasSevenZipMagic(const wchar_t* path)
    {
        HANDLE file = CreateFileW(
            path,
            GENERIC_READ,
            FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN,
            nullptr);
        if (file == INVALID_HANDLE_VALUE)
        {
            return false;
        }

        LARGE_INTEGER size;
        bool found = false;
        if (GetFileSizeEx(file, &size) && size.QuadPart >= 6)
        {
            unsigned char* buffer = static_cast<unsigned char*>(HeapAlloc(GetProcessHeap(), 0, 65536 + 6));
            if (buffer != nullptr)
            {
                long long limit = size.QuadPart < static_cast<long long>(kMagicScanLimit)
                    ? size.QuadPart
                    : static_cast<long long>(kMagicScanLimit);
                long long position = 0;
                size_t carry = 0;
                while (position < limit && !found)
                {
                    const DWORD toRead = static_cast<DWORD>(limit - position < 65536 ? limit - position : 65536);
                    DWORD read = 0;
                    if (!ReadFile(file, buffer + carry, toRead, &read, nullptr) || read == 0)
                    {
                        break;
                    }
                    const size_t total = carry + read;
                    for (size_t i = 0; i + 6 <= total; ++i)
                    {
                        bool match = true;
                        for (size_t j = 0; j < 6; ++j)
                        {
                            if (buffer[i + j] != kSevenZipMagic[j])
                            {
                                match = false;
                                break;
                            }
                        }
                        if (match)
                        {
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        carry = total >= 5 ? 5 : total;
                        for (size_t i = 0; i < carry; ++i)
                        {
                            buffer[i] = buffer[total - carry + i];
                        }
                    }
                    position += read;
                }
                HeapFree(GetProcessHeap(), 0, buffer);
            }
        }
        CloseHandle(file);
        return found;
    }

    bool IsArchivePath(const wchar_t* path)
    {
        wchar_t leaf[kNameCap];
        if (!GetLeafName(path, leaf, kNameCap))
        {
            return false;
        }
        const size_t length = WLen(leaf);
        if (IsSplitArchiveName(leaf, length))
        {
            return true;
        }
        if (EndsWithNoCase(leaf, length, L".exe"))
        {
            return FileExistsPath(path) && FileHasSevenZipMagic(path);
        }
        for (const wchar_t* suffix : kArchiveSuffixes)
        {
            if (EndsWithNoCase(leaf, length, suffix))
            {
                return true;
            }
        }
        return false;
    }

    struct TextBuilder
    {
        wchar_t* buffer;
        size_t capacity;
        size_t length;
        bool overflow;

        void Init(wchar_t* destination, size_t cap)
        {
            buffer = destination;
            capacity = cap;
            length = 0;
            overflow = false;
            if (capacity > 0)
            {
                buffer[0] = 0;
            }
        }

        void AppendChar(wchar_t ch)
        {
            if (length + 1 >= capacity)
            {
                overflow = true;
                return;
            }
            buffer[length++] = ch;
            buffer[length] = 0;
        }

        void Append(const wchar_t* text)
        {
            if (text == nullptr)
            {
                return;
            }
            while (*text != 0)
            {
                AppendChar(*text++);
            }
        }

        void AppendEscaped(const wchar_t* text)
        {
            if (text == nullptr)
            {
                return;
            }
            while (*text != 0)
            {
                if (*text == L'&')
                {
                    AppendChar(L'&');
                }
                AppendChar(*text++);
            }
        }
    };

    bool AppendCommandLineArg(TextBuilder& builder, const wchar_t* argument)
    {
        builder.AppendChar(L' ');
        builder.AppendChar(L'"');
        if (argument != nullptr)
        {
            size_t backslashes = 0;
            for (const wchar_t* cursor = argument; *cursor != 0; ++cursor)
            {
                if (*cursor == L'\\')
                {
                    ++backslashes;
                }
                else if (*cursor == L'"')
                {
                    // Double any pending backslashes, then precede the quote with one more.
                    for (size_t i = 0; i < backslashes * 2 + 1; ++i)
                    {
                        builder.AppendChar(L'\\');
                    }
                    builder.AppendChar(L'"');
                    backslashes = 0;
                }
                else
                {
                    for (size_t i = 0; i < backslashes; ++i)
                    {
                        builder.AppendChar(L'\\');
                    }
                    backslashes = 0;
                    builder.AppendChar(*cursor);
                }
            }
            // Escape trailing backslashes so the closing quote is not consumed by the parser.
            for (size_t i = 0; i < backslashes * 2; ++i)
            {
                builder.AppendChar(L'\\');
            }
        }
        builder.AppendChar(L'"');
        return !builder.overflow;
    }

    bool GetAppPathExe(HKEY root, wchar_t* output, size_t capacity)
    {
        HeapChars value(kMaxPathChars);
        if (value.ptr == nullptr)
        {
            return false;
        }
        DWORD size = static_cast<DWORD>(kMaxPathChars * sizeof(wchar_t));
        const wchar_t* appPathKey = L"Software\\Microsoft\\Windows\\CurrentVersion\\App Paths\\NullZip.exe";
        if (RegGetValueW(root, appPathKey, nullptr, RRF_RT_REG_SZ, nullptr, value.ptr, &size) != ERROR_SUCCESS)
        {
            return false;
        }
        size_t length = WLen(value.ptr);
        while (length > 0 && (value.ptr[length - 1] == L' ' || value.ptr[length - 1] == L'\t'))
        {
            --length;
        }
        size_t start = 0;
        if (length >= 2 && value.ptr[0] == L'"' && value.ptr[length - 1] == L'"')
        {
            start = 1;
            --length;
        }
        if (length <= start || length - start + 1 > capacity)
        {
            return false;
        }
        return CopyRange(output, capacity, value.ptr + start, length - start) && FileExistsPath(output);
    }

    bool ResolveExePath(wchar_t* output, size_t capacity)
    {
        if (GetAppPathExe(HKEY_CURRENT_USER, output, capacity) ||
            GetAppPathExe(HKEY_LOCAL_MACHINE, output, capacity))
        {
            return true;
        }

        HeapChars modulePath(kMaxPathChars);
        if (modulePath.ptr == nullptr)
        {
            return false;
        }
        const DWORD moduleLength = GetModuleFileNameW(g_hModuleInstance, modulePath.ptr, static_cast<DWORD>(kMaxPathChars));
        if (moduleLength > 0 && moduleLength < kMaxPathChars)
        {
            size_t slash = moduleLength;
            while (slash > 0 && !IsSlash(modulePath.ptr[slash - 1]))
            {
                --slash;
            }
            const wchar_t* exeName = L"NullZip.exe";
            const size_t nameLength = WLen(exeName);
            if (slash + nameLength + 1 <= capacity)
            {
                for (size_t i = 0; i < slash; ++i)
                {
                    output[i] = modulePath.ptr[i];
                }
                for (size_t i = 0; i < nameLength; ++i)
                {
                    output[slash + i] = exeName[i];
                }
                output[slash + nameLength] = 0;
                if (FileExistsPath(output))
                {
                    return true;
                }
            }
        }
        return false;
    }

    bool IsValidCommandOffset(UINT offset)
    {
        return (offset >= kCmdOpen && offset <= kCmdChecksumAll) || offset == kCmdCrcSubmenu;
    }

    const wchar_t* HelpTextForOffset(UINT offset)
    {
        switch (offset)
        {
            case kCmdOpen: return L"Open this archive in NullZip";
            case kCmdExtract: return L"Extract files from this archive";
            case kCmdExtractHere: return L"Extract all files into this folder";
            case kCmdExtractTo: return L"Extract all files into a new folder";
            case kCmdAddArchive: return L"Create a new archive with NullZip";
            case kCmdAddArchiveEmail: return L"Create an archive and attach it to a new email";
            case kCmdQuick7z: return L"Create a 7z archive beside the selection";
            case kCmdQuick7zEmail: return L"Create a 7z archive and attach it to a new email";
            case kCmdQuickZip: return L"Create a ZIP archive beside the selection";
            case kCmdQuickZipEmail: return L"Create a ZIP archive and attach it to a new email";
            case kCmdChecksumAll: return L"Compute every supported checksum for the selection";
            default:
                if (offset >= kCmdChecksumBase && offset < kCmdChecksumBase + kChecksumCommandCount)
                {
                    return L"Compute this checksum for the selection";
                }
                return L"NullZip";
        }
    }

    HRESULT CopyAnsiString(const wchar_t* source, char* destination, UINT capacity)
    {
        if (destination == nullptr || capacity == 0)
        {
            return E_INVALIDARG;
        }
        const int written = WideCharToMultiByte(CP_ACP, 0, source, -1, destination, static_cast<int>(capacity), nullptr, nullptr);
        if (written <= 0)
        {
            destination[0] = 0;
            return E_FAIL;
        }
        destination[capacity - 1] = 0;
        return S_OK;
    }

    HRESULT CopyWideString(const wchar_t* source, wchar_t* destination, UINT capacity)
    {
        if (destination == nullptr || capacity == 0)
        {
            return E_INVALIDARG;
        }
        UINT index = 0;
        while (index + 1 < capacity && source[index] != 0)
        {
            destination[index] = source[index];
            ++index;
        }
        destination[index] = 0;
        return S_OK;
    }
}

// ---------------------------------------------------------------------------------------------
// ShellExt: IShellExtInit + IContextMenu3
// ---------------------------------------------------------------------------------------------

class ShellExt final : public IShellExtInit, public IContextMenu3
{
public:
    ShellExt()
        : _refCount(1)
        , _paths(nullptr)
        , _pathCount(0)
        , _truncated(false)
    {
        InterlockedIncrement(&g_serverCount);
    }

    ~ShellExt()
    {
        ClearPaths();
        InterlockedDecrement(&g_serverCount);
    }

    // IUnknown
    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (ppv == nullptr)
        {
            return E_POINTER;
        }
        *ppv = nullptr;
        if (GuidEquals(riid, kIidUnknown) || GuidEquals(riid, kIidShellExtInit))
        {
            // IUnknown is always answered with the same IShellExtInit subobject pointer so COM
            // identity stays consistent across the two inherited interface vtables.
            *ppv = static_cast<IShellExtInit*>(this);
        }
        else if (GuidEquals(riid, kIidContextMenu) ||
                 GuidEquals(riid, kIidContextMenu2) ||
                 GuidEquals(riid, kIidContextMenu3))
        {
            *ppv = static_cast<IContextMenu3*>(this);
        }
        else
        {
            return E_NOINTERFACE;
        }
        AddRef();
        return S_OK;
    }

    STDMETHODIMP_(ULONG) AddRef() override
    {
        return static_cast<ULONG>(InterlockedIncrement(&_refCount));
    }

    STDMETHODIMP_(ULONG) Release() override
    {
        const LONG remaining = InterlockedDecrement(&_refCount);
        if (remaining == 0)
        {
            delete this;
        }
        return static_cast<ULONG>(remaining);
    }

    // IShellExtInit
    STDMETHODIMP Initialize(PCIDLIST_ABSOLUTE pidlFolder, IDataObject* pdtobj, HKEY hkeyProgID) override
    {
        (void)pidlFolder;
        (void)hkeyProgID;
        ClearPaths();
        if (pdtobj == nullptr)
        {
            return S_OK;
        }

        FORMATETC format = {};
        format.cfFormat = static_cast<CLIPFORMAT>(CF_HDROP);
        format.dwAspect = DVASPECT_CONTENT;
        format.lindex = -1;
        format.tymed = TYMED_HGLOBAL;
        if (pdtobj->QueryGetData(&format) != S_OK)
        {
            return S_OK;
        }

        STGMEDIUM medium = {};
        if (pdtobj->GetData(&format, &medium) != S_OK)
        {
            return S_OK;
        }

        HDROP drop = nullptr;
        if (medium.tymed == TYMED_HGLOBAL && medium.hGlobal != nullptr)
        {
            drop = static_cast<HDROP>(GlobalLock(medium.hGlobal));
        }
        if (drop == nullptr)
        {
            ReleaseStgMedium(&medium);
            return S_OK;
        }

        UINT count = DragQueryFileW(drop, 0xFFFFFFFFU, nullptr, 0);
        if (count > kMaxSelectedPaths)
        {
            _truncated = true;
            count = kMaxSelectedPaths;
        }

        if (count > 0)
        {
            _paths = static_cast<wchar_t**>(HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, count * sizeof(wchar_t*)));
            if (_paths == nullptr)
            {
                GlobalUnlock(medium.hGlobal);
                ReleaseStgMedium(&medium);
                return E_OUTOFMEMORY;
            }
            _pathCount = count;
            for (UINT i = 0; i < count; ++i)
            {
                const UINT length = DragQueryFileW(drop, i, nullptr, 0);
                wchar_t* value = static_cast<wchar_t*>(HeapAlloc(GetProcessHeap(), 0, (static_cast<size_t>(length) + 1) * sizeof(wchar_t)));
                if (value == nullptr)
                {
                    GlobalUnlock(medium.hGlobal);
                    ReleaseStgMedium(&medium);
                    ClearPaths();
                    return E_OUTOFMEMORY;
                }
                DragQueryFileW(drop, i, value, length + 1);
                _paths[i] = value;
            }
        }

        GlobalUnlock(medium.hGlobal);
        ReleaseStgMedium(&medium);
        return S_OK;
    }

    // IContextMenu
    STDMETHODIMP QueryContextMenu(HMENU hmenu, UINT indexMenu, UINT idCmdFirst, UINT idCmdLast, UINT uFlags) override
    {
        if ((uFlags & (CMF_DEFAULTONLY | CMF_NOVERBS)) != 0 || _pathCount == 0 || hmenu == nullptr)
        {
            return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0);
        }
        if (idCmdLast < idCmdFirst || idCmdLast - idCmdFirst < kCommandCount - 1)
        {
            return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, 0);
        }

        HeapChars scratch(kNameCap * 2 + kLabelCap);
        if (scratch.ptr == nullptr)
        {
            return E_OUTOFMEMORY;
        }
        wchar_t* baseName = scratch.ptr;
        wchar_t* folderName = baseName + kNameCap;
        wchar_t* label = folderName + kNameCap;
        if (!BuildArchiveBaseName(_paths, _pathCount, baseName, kNameCap))
        {
            return E_FAIL;
        }

        HMENU submenu = CreatePopupMenu();
        if (submenu == nullptr)
        {
            return E_OUTOFMEMORY;
        }

        bool isArchive = _pathCount > 0;
        for (UINT i = 0; i < _pathCount && isArchive; ++i)
        {
            if (_paths[i] == nullptr || !IsArchivePath(_paths[i]))
            {
                isArchive = false;
            }
        }

        if (isArchive)
        {
            if (_pathCount == 1)
            {
                AddStringItem(submenu, idCmdFirst + kCmdOpen, L"Open archive");
            }
            AddStringItem(submenu, idCmdFirst + kCmdExtract, L"Extract files...");
            AddStringItem(submenu, idCmdFirst + kCmdExtractHere, L"Extract Here");

            if (_pathCount == 1)
            {
                if (!GetExtractFolderName(_paths[0], folderName, kNameCap))
                {
                    CopyRange(folderName, kNameCap, L"extracted", 9);
                }
                TextBuilder builder;
                builder.Init(label, kLabelCap);
                builder.Append(L"Extract to \"");
                builder.AppendEscaped(folderName);
                builder.Append(L"\\\"");
                AddStringItem(submenu, idCmdFirst + kCmdExtractTo, label);
            }
            else
            {
                AddStringItem(submenu, idCmdFirst + kCmdExtractTo, L"Extract to separate folders");
            }
            AppendSeparator(submenu);
        }

        AddStringItem(submenu, idCmdFirst + kCmdAddArchive, L"Add to archive...");
        AddStringItem(submenu, idCmdFirst + kCmdAddArchiveEmail, L"Compress and email...");

        const bool show7z = !QuickTargetConflicts(_paths, _pathCount, L"7z");
        const bool showZip = !QuickTargetConflicts(_paths, _pathCount, L"zip");
        if (show7z || showZip)
        {
            AppendSeparator(submenu);
            if (show7z)
            {
                AppendQuickItems(submenu, idCmdFirst, baseName, L"7z", kCmdQuick7z, kCmdQuick7zEmail, label, kLabelCap);
            }
            if (showZip)
            {
                AppendQuickItems(submenu, idCmdFirst, baseName, L"zip", kCmdQuickZip, kCmdQuickZipEmail, label, kLabelCap);
            }
        }

        AppendSeparator(submenu);

        HMENU checksumMenu = CreatePopupMenu();
        if (checksumMenu == nullptr)
        {
            DestroyMenu(submenu);
            return E_OUTOFMEMORY;
        }
        for (UINT i = 0; i < kChecksumCommandCount; ++i)
        {
            AddStringItem(checksumMenu, idCmdFirst + kCmdChecksumBase + i, kChecksumCommands[i].label);
        }
        AppendSeparator(checksumMenu);
        AddStringItem(checksumMenu, idCmdFirst + kCmdChecksumAll, L"* All checksums");

        MENUITEMINFOW crcItem = {};
        crcItem.cbSize = sizeof(crcItem);
        crcItem.fMask = MIIM_FTYPE | MIIM_ID | MIIM_STRING | MIIM_SUBMENU;
        crcItem.fType = MFT_STRING;
        crcItem.wID = idCmdFirst + kCmdCrcSubmenu;
        crcItem.hSubMenu = checksumMenu;
        crcItem.dwTypeData = const_cast<wchar_t*>(L"CRC SHA");
        if (!InsertMenuItemW(submenu, GetMenuItemCount(submenu), TRUE, &crcItem))
        {
            DestroyMenu(checksumMenu);
            DestroyMenu(submenu);
            return E_FAIL;
        }

        MENUITEMINFOW topItem = {};
        topItem.cbSize = sizeof(topItem);
        topItem.fMask = MIIM_FTYPE | MIIM_ID | MIIM_STRING | MIIM_SUBMENU;
        topItem.fType = MFT_STRING;
        topItem.wID = idCmdFirst;
        topItem.hSubMenu = submenu;
        topItem.dwTypeData = const_cast<wchar_t*>(L"NullZip");
        if (!InsertMenuItemW(hmenu, indexMenu, TRUE, &topItem))
        {
            DestroyMenu(submenu);
            return E_FAIL;
        }

        return MAKE_HRESULT(SEVERITY_SUCCESS, FACILITY_NULL, kCommandCount);
    }

    STDMETHODIMP InvokeCommand(CMINVOKECOMMANDINFO* pici) override
    {
        if (pici == nullptr || _pathCount == 0)
        {
            return E_INVALIDARG;
        }

        UINT_PTR verb = reinterpret_cast<UINT_PTR>(pici->lpVerb);
        if ((pici->fMask & CMIC_MASK_UNICODE) != 0 && pici->cbSize >= sizeof(CMINVOKECOMMANDINFOEX))
        {
            const auto* extended = reinterpret_cast<const CMINVOKECOMMANDINFOEX*>(pici);
            if (extended->lpVerbW != nullptr && HIWORD(reinterpret_cast<UINT_PTR>(extended->lpVerbW)) == 0)
            {
                verb = reinterpret_cast<UINT_PTR>(extended->lpVerbW);
            }
        }
        if (verb == 0 || HIWORD(verb) != 0)
        {
            return E_INVALIDARG;
        }

        const UINT offset = LOWORD(verb);
        if (!IsValidCommandOffset(offset) || offset == kCmdCrcSubmenu)
        {
            return E_INVALIDARG;
        }
        if (_truncated)
        {
            MessageBoxW(
                pici->hwnd,
                L"Too many items are selected for a quick action. Select fewer items and try again.",
                L"NullZip",
                MB_OK | MB_ICONINFORMATION);
            return E_FAIL;
        }

        wchar_t* commandLine = static_cast<wchar_t*>(HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, kMaxCommandLineChars * sizeof(wchar_t)));
        wchar_t* exePath = static_cast<wchar_t*>(HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, kMaxPathChars * sizeof(wchar_t)));
        if (commandLine == nullptr || exePath == nullptr)
        {
            if (commandLine != nullptr) HeapFree(GetProcessHeap(), 0, commandLine);
            if (exePath != nullptr) HeapFree(GetProcessHeap(), 0, exePath);
            return E_OUTOFMEMORY;
        }

        if (!ResolveExePath(exePath, kMaxPathChars))
        {
            HeapFree(GetProcessHeap(), 0, commandLine);
            HeapFree(GetProcessHeap(), 0, exePath);
            MessageBoxW(
                pici->hwnd,
                L"NullZip.exe could not be found. Run NullZip setup again to repair the installation.",
                L"NullZip",
                MB_OK | MB_ICONERROR);
            return E_FAIL;
        }

        TextBuilder builder;
        builder.Init(commandLine, kMaxCommandLineChars);
        builder.AppendChar(L'"');
        for (const wchar_t* cursor = exePath; *cursor != 0; ++cursor)
        {
            builder.AppendChar(*cursor);
        }
        builder.AppendChar(L'"');

        bool ok = true;
        switch (offset)
        {
            case kCmdOpen:
                builder.Append(L" --open");
                ok = AppendCommandLineArg(builder, _paths[0]);
                break;
            case kCmdExtract:
                builder.Append(L" --extract");
                ok = AppendAllPaths(builder);
                break;
            case kCmdExtractHere:
                builder.Append(L" --extract-here");
                ok = AppendAllPaths(builder);
                break;
            case kCmdExtractTo:
                builder.Append(L" --extract-to");
                ok = AppendAllPaths(builder);
                break;
            case kCmdAddArchive:
            case kCmdAddArchiveEmail:
                builder.Append(L" --compress");
                ok = AppendAllPaths(builder);
                if (ok && offset == kCmdAddArchiveEmail)
                {
                    builder.Append(L" --email");
                }
                break;
            case kCmdQuick7z:
            case kCmdQuick7zEmail:
                builder.Append(L" --quick 7z");
                ok = AppendAllPaths(builder);
                if (ok && offset == kCmdQuick7zEmail)
                {
                    builder.Append(L" --email");
                }
                break;
            case kCmdQuickZip:
            case kCmdQuickZipEmail:
                builder.Append(L" --quick zip");
                ok = AppendAllPaths(builder);
                if (ok && offset == kCmdQuickZipEmail)
                {
                    builder.Append(L" --email");
                }
                break;
            case kCmdChecksumAll:
                builder.Append(L" --checksum all");
                ok = AppendAllPaths(builder);
                break;
            default:
                if (offset >= kCmdChecksumBase && offset < kCmdChecksumBase + kChecksumCommandCount)
                {
                    builder.Append(L" --checksum ");
                    builder.Append(kChecksumCommands[offset - kCmdChecksumBase].id);
                    ok = AppendAllPaths(builder);
                }
                else
                {
                    ok = false;
                }
                break;
        }

        if (!ok || builder.overflow)
        {
            HeapFree(GetProcessHeap(), 0, commandLine);
            HeapFree(GetProcessHeap(), 0, exePath);
            MessageBoxW(
                pici->hwnd,
                L"The selection is too large for this action. Select fewer items and try again.",
                L"NullZip",
                MB_OK | MB_ICONINFORMATION);
            return E_FAIL;
        }

        AllowSetForegroundWindow(ASFW_ANY);
        STARTUPINFOW startup = {};
        startup.cb = sizeof(startup);
        PROCESS_INFORMATION process = {};
        const BOOL created = CreateProcessW(
            exePath,
            commandLine,
            nullptr,
            nullptr,
            FALSE,
            0,
            nullptr,
            nullptr,
            &startup,
            &process);
        const DWORD lastError = GetLastError();
        if (created)
        {
            CloseHandle(process.hThread);
            CloseHandle(process.hProcess);
        }

        HeapFree(GetProcessHeap(), 0, commandLine);
        HeapFree(GetProcessHeap(), 0, exePath);

        if (!created)
        {
            MessageBoxW(
                pici->hwnd,
                L"NullZip could not be started. Run NullZip setup again to repair the installation.",
                L"NullZip",
                MB_OK | MB_ICONERROR);
            return HRESULT_FROM_WIN32(lastError);
        }
        return S_OK;
    }

    STDMETHODIMP GetCommandString(UINT_PTR idCmd, UINT uType, UINT* pwReserved, CHAR* pszName, UINT cchMax) override
    {
        (void)pwReserved;
        if (idCmd >= kCommandCount)
        {
            return E_INVALIDARG;
        }

        const UINT baseType = uType & 0x3U;
        const bool wide = (uType & GCS_UNICODE) != 0;
        if (baseType == (GCS_VALIDATEA & 0x3U))
        {
            return IsValidCommandOffset(static_cast<UINT>(idCmd)) ? S_OK : S_FALSE;
        }
        if (baseType == (GCS_HELPTEXTA & 0x3U))
        {
            const wchar_t* help = HelpTextForOffset(static_cast<UINT>(idCmd));
            if (wide)
            {
                return CopyWideString(help, reinterpret_cast<wchar_t*>(pszName), cchMax);
            }
            return CopyAnsiString(help, pszName, cchMax);
        }
        return E_NOTIMPL;
    }

    // IContextMenu2
    STDMETHODIMP HandleMenuMsg(UINT uMsg, WPARAM wParam, LPARAM lParam) override
    {
        LRESULT result = 0;
        return HandleMenuMsg2(uMsg, wParam, lParam, &result);
    }

    // IContextMenu3
    STDMETHODIMP HandleMenuMsg2(UINT uMsg, WPARAM wParam, LPARAM lParam, LRESULT* plResult) override
    {
        (void)wParam;
        (void)lParam;
        if (plResult != nullptr)
        {
            *plResult = 0;
        }
        if (uMsg == WM_INITMENUPOPUP || uMsg == WM_DRAWITEM || uMsg == WM_MEASUREITEM || uMsg == WM_MENUCHAR)
        {
            return S_OK;
        }
        return S_OK;
    }

private:
    void ClearPaths()
    {
        if (_paths != nullptr)
        {
            for (UINT i = 0; i < _pathCount; ++i)
            {
                if (_paths[i] != nullptr)
                {
                    HeapFree(GetProcessHeap(), 0, _paths[i]);
                }
            }
            HeapFree(GetProcessHeap(), 0, _paths);
            _paths = nullptr;
        }
        _pathCount = 0;
        _truncated = false;
    }

    static void AddStringItem(HMENU menu, UINT id, const wchar_t* label)
    {
        MENUITEMINFOW item = {};
        item.cbSize = sizeof(item);
        item.fMask = MIIM_FTYPE | MIIM_ID | MIIM_STRING;
        item.fType = MFT_STRING;
        item.wID = id;
        item.dwTypeData = const_cast<wchar_t*>(label);
        InsertMenuItemW(menu, GetMenuItemCount(menu), TRUE, &item);
    }

    static void AppendSeparator(HMENU menu)
    {
        MENUITEMINFOW item = {};
        item.cbSize = sizeof(item);
        item.fMask = MIIM_FTYPE;
        item.fType = MFT_SEPARATOR;
        InsertMenuItemW(menu, GetMenuItemCount(menu), TRUE, &item);
    }

    static void AppendQuickItems(
        HMENU menu,
        UINT idCmdFirst,
        const wchar_t* baseName,
        const wchar_t* extension,
        UINT addOffset,
        UINT emailOffset,
        wchar_t* label,
        size_t labelCapacity)
    {
        TextBuilder builder;

        builder.Init(label, labelCapacity);
        builder.Append(L"Add to \"");
        builder.AppendEscaped(baseName);
        builder.Append(L".");
        builder.Append(extension);
        builder.Append(L"\"");
        AddStringItem(menu, idCmdFirst + addOffset, label);

        builder.Init(label, labelCapacity);
        builder.Append(L"Compress to \"");
        builder.AppendEscaped(baseName);
        builder.Append(L".");
        builder.Append(extension);
        builder.Append(L"\" and email");
        AddStringItem(menu, idCmdFirst + emailOffset, label);
    }

    bool AppendAllPaths(TextBuilder& builder)
    {
        for (UINT i = 0; i < _pathCount; ++i)
        {
            if (!AppendCommandLineArg(builder, _paths[i]))
            {
                return false;
            }
        }
        return true;
    }

    volatile LONG _refCount;
    wchar_t** _paths;
    UINT _pathCount;
    bool _truncated;
};

// ---------------------------------------------------------------------------------------------
// Class factory and DLL exports
// ---------------------------------------------------------------------------------------------

class ClassFactory final : public IClassFactory
{
public:
    ClassFactory()
        : _refCount(1)
    {
        InterlockedIncrement(&g_serverCount);
    }

    ~ClassFactory()
    {
        InterlockedDecrement(&g_serverCount);
    }

    STDMETHODIMP QueryInterface(REFIID riid, void** ppv) override
    {
        if (ppv == nullptr)
        {
            return E_POINTER;
        }
        *ppv = nullptr;
        if (GuidEquals(riid, kIidUnknown) || GuidEquals(riid, kIidClassFactory))
        {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        return E_NOINTERFACE;
    }

    STDMETHODIMP_(ULONG) AddRef() override
    {
        return static_cast<ULONG>(InterlockedIncrement(&_refCount));
    }

    STDMETHODIMP_(ULONG) Release() override
    {
        const LONG remaining = InterlockedDecrement(&_refCount);
        if (remaining == 0)
        {
            delete this;
        }
        return static_cast<ULONG>(remaining);
    }

    STDMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
    {
        if (ppv == nullptr)
        {
            return E_POINTER;
        }
        *ppv = nullptr;
        if (outer != nullptr)
        {
            return CLASS_E_NOAGGREGATION;
        }
        void* memory = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(ShellExt));
        if (memory == nullptr)
        {
            return E_OUTOFMEMORY;
        }
        auto* instance = new (memory) ShellExt();
        const HRESULT hr = instance->QueryInterface(riid, ppv);
        instance->Release();
        return hr;
    }

    STDMETHODIMP LockServer(BOOL lock) override
    {
        if (lock)
        {
            InterlockedIncrement(&g_serverCount);
        }
        else
        {
            InterlockedDecrement(&g_serverCount);
        }
        return S_OK;
    }

private:
    volatile LONG _refCount;
};

extern "C" HRESULT __stdcall DllGetClassObject(REFCLSID rclsid, REFIID riid, LPVOID* ppv)
{
    if (ppv == nullptr)
    {
        return E_POINTER;
    }
    *ppv = nullptr;
    if (!GuidEquals(rclsid, kClsid))
    {
        return CLASS_E_CLASSNOTAVAILABLE;
    }
    void* memory = HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, sizeof(ClassFactory));
    if (memory == nullptr)
    {
        return E_OUTOFMEMORY;
    }
    auto* factory = new (memory) ClassFactory();
    const HRESULT hr = factory->QueryInterface(riid, ppv);
    factory->Release();
    return hr;
}

extern "C" HRESULT __stdcall DllCanUnloadNow()
{
    return g_serverCount == 0 ? S_OK : S_FALSE;
}

extern "C" BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_hModuleInstance = instance;
        DisableThreadLibraryCalls(instance);
    }
    return TRUE;
}
