#include <cstdio>

#include "demo.h"

int main(int argc, char* argv[])
{
    std::printf("[gcc] argc=%d  demo_add(2,3)=%d  DEMO_VALUE=%d\n",
                argc, demo_add(2, 3), DEMO_VALUE);
    return 0;
}
