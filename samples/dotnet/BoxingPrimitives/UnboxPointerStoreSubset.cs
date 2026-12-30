            Console.WriteLine("invoked " + typeof(Depth).GetMethod("HasFlag")
                .Invoke(Written(Depth.Surface, Depth.Floor), new object[] { Depth.Floor }));