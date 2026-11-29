// Both projects in this folder compile this file, each into its own namespace, so the tests can reference both.
#if NET10_0_OR_GREATER
namespace SiblingProjects.Ten
#else
namespace SiblingProjects.Eight
#endif
{
    public static class Calc
    {
        public static int Grow(int n) => n + 1;
    }
}
