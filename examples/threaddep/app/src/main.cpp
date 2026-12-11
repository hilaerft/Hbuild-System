#include <cstdio>
#include <windows.h>

typedef int (*XY_MainFn)(int, char*[]);

int main(int argc, char* argv[])
{
    std::printf("[app] argc=%d\n", argc);
    for (int i = 0; i < argc; ++i)
        std::printf("  [app] argv[%d] = %s\n", i, argv[i]);

    HMODULE module = LoadLibraryA("xy.dll");
    if (module == nullptr)
    {
        std::printf("[app] LoadLibraryA(xy.dll) failed, GetLastError=%lu\n", GetLastError());
        return 2;
    }

    XY_MainFn fn = (XY_MainFn)GetProcAddress(module, "XY_Main");
    if (fn == nullptr)
    {
        std::printf("[app] GetProcAddress(XY_Main) failed\n");
        FreeLibrary(module);
        return 3;
    }

    int result = fn(argc, argv);
    std::printf("[app] XY_Main returned %d\n", result);
    FreeLibrary(module);
    return 0;
}
