namespace DnZstd.Engine
{
    /*-********************************************
     *  bitStream decoding API (read backward)
     **********************************************/
    internal unsafe struct BIT_DStream_t
    {
        public nuint bitContainer;
        public uint bitsConsumed;
        public sbyte* ptr;
        public sbyte* start;
        public sbyte* limitPtr;
    }
}
