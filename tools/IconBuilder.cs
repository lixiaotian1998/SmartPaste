using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

static class IconBuilder
{
    [STAThread]
    static void Main(string[] args)
    {
        int[] sizes = {16,20,24,32,40,48,64,128,256};
        using (var stream=new BinaryWriter(File.Create(args[0])))
        {
            stream.Write((short)0); stream.Write((short)1); stream.Write((short)sizes.Length);
            int offset=6 + sizes.Length*16;
            foreach (int size in sizes)
            {
                var visual=new DrawingVisual();
                using (var dc=visual.RenderOpen())
                {
                    dc.PushTransform(new ScaleTransform(size/64.0,size/64.0));
                    var blue=new LinearGradientBrush(Color.FromRgb(76,136,252),Color.FromRgb(43,61,205),65);
                    dc.DrawRoundedRectangle(blue,null,new Rect(1,1,62,62),15,15);
                    dc.DrawRoundedRectangle(Brushes.White,null,new Rect(15,15,34,38),5,5);
                    var ink=new SolidColorBrush(Color.FromRgb(47,89,222));
                    dc.DrawRoundedRectangle(Brushes.White,new Pen(ink,3),new Rect(23,10,18,10),3.5,3.5);
                    dc.DrawRoundedRectangle(ink,null,new Rect(21,27,22,4),1.5,1.5);
                    dc.DrawRoundedRectangle(ink,null,new Rect(21,36,14,4),1.5,1.5);
                    dc.DrawEllipse(new SolidColorBrush(Color.FromRgb(6,177,148)),null,new Point(47,47),12,12);
                    dc.DrawGeometry(null, new Pen(Brushes.White,3.4) {StartLineCap=PenLineCap.Round, EndLineCap=PenLineCap.Round,LineJoin=PenLineJoin.Round},
                        Geometry.Parse("M41,47 L45,51 L53,43"));
                    dc.Pop();
                }
                var bitmap=new RenderTargetBitmap(size,size,96,96,PixelFormats.Pbgra32);
                bitmap.Render(visual);
                var encoder=new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                var memory=new MemoryStream();
                encoder.Save(memory);
                byte[] bytes=memory.ToArray();
                stream.Write((byte)size); stream.Write((byte)size); stream.Write((short)0);
                stream.Write((short)1); stream.Write((short)32);
                stream.Write(bytes.Length); stream.Write(offset);
                long after=stream.BaseStream.Position;
                stream.BaseStream.Position=offset;
                stream.Write(bytes);
                offset += bytes.Length;
                stream.BaseStream.Position=after;
            }
        }
    }
}
