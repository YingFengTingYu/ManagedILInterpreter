// Use the guest-equivalent host storage types where the host BCL lacks the
// modern wide scalars. Their guest identity is described by Cecil, not by
// the CLR name of these internal structs.
#if NETSTANDARD2_0
global using Half = ManagedILInterpreter.PortableHalf;
global using Int128 = ManagedILInterpreter.PortableInt128;
global using UInt128 = ManagedILInterpreter.PortableUInt128;
#endif
