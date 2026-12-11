#include "xy.h"
#include "xy_parts.h"
#include <cstdio>

extern "C" XY_API int XY_Main(int argc, char* argv[])
{
    int total = 0;

    for (int i = 0; i < argc; ++i)
    {
        std::printf("  [xy] argv[%d] = %s\n", i, argv[i]);
        total += i + 1;
    }

    total += xy_parts_sum();
    std::printf("[xy] argc=%d total=%d\n", argc, total);
    return total;
}
