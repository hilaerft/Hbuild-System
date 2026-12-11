#pragma once

#ifdef XY_EXPORTS
#define XY_API __declspec(dllexport)
#else
#define XY_API __declspec(dllimport)
#endif

#ifdef __cplusplus
extern "C" {
#endif

XY_API int XY_Main(int argc, char* argv[]);

#ifdef __cplusplus
}
#endif
