using Opti.SoftwareDownloadQualification;

if(args.Length==0||args.SequenceEqual(new[]{"--portable-contract-only"}))
{
    try{await PortableTests.Run();Console.WriteLine("SOFTWARE_DOWNLOAD_QUALIFICATION=PASS;portableTransport=PASS;nativeCalls=0;production=Unavailable");return 0;}
    catch(Exception e){Console.WriteLine($"SOFTWARE_DOWNLOAD_QUALIFICATION=FAIL;type={e.GetType().Name};production=Unavailable");return 1;}
}
if(args.SequenceEqual(new[]{"--owned-inert-native-witness"}))
{
    using var cancellation=new CancellationTokenSource();
    ConsoleCancelEventHandler handler=(_,e)=>{e.Cancel=true;cancellation.Cancel();};
    Console.CancelKeyPress+=handler;
    try{return await NativeCustodyWitness.Run(cancellation.Token);}
    finally{Console.CancelKeyPress-=handler;}
}
Console.WriteLine("SOFTWARE_DOWNLOAD_QUALIFICATION=UNAVAILABLE;reason=FixedFixtureArgumentsOnly;nativeCalls=0;production=Unavailable");return 2;
