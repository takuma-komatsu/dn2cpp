namespace DnZstd.Engine
{
    internal unsafe struct COVER_best_s
    {
        public void* dict;
        public nuint dictSize;
        public ZDICT_cover_params_t parameters;
        public nuint compressedSize;
    }
}
