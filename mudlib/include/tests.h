// 測試檔的 assertion macro：inherit "/std/test_assert"；再用 ASSERT/ASSERT_EQ。

#define ASSERT(x) assert((x) ? 1 : 0, #x)
#define ASSERT_EQ(a, b) assert_eq(a, b, #a " == " #b)
#define ASSERT_NE(a, b) assert((a) != (b), #a " != " #b)
#define ASSERT2(x, msg) assert((x) ? 1 : 0, msg)
#define ASSERT_GT(a, b) assert((a) > (b), #a " > " #b)
