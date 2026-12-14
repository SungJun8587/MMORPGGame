using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
namespace Game.MapEditor;

internal static class CollisionReview
{
    internal sealed record Shape(bool Circle, double X, double Y, double W, double H, double R)
    {
        public bool Contains(double x, double y, double radius = 0.5)
        {
            if (Circle) return Math.Pow(x-X,2)+Math.Pow(y-Y,2)<=Math.Pow(R+radius,2);
            return x >= X-radius && x <= X+W+radius && y >= Y-radius && y <= Y+H+radius;
        }
    }
    internal static List<Shape> Load(string path, uint zone)
    {
        using var doc=JsonDocument.Parse(File.ReadAllText(path));
        var result=new List<Shape>();
        foreach(var row in doc.RootElement.GetProperty("Block").EnumerateArray())
        {
            bool selected = row.GetProperty("ZoneId").GetUInt32()==zone;
            double Read(string key) {
                double value=row.GetProperty(key).GetDouble();
                if(!double.IsFinite(value)) throw new InvalidDataException("Invalid Block.json: "+key);
                return value;
            }
            string? type=row.GetProperty("Type").GetString();
            double x=Read("X"), y=Read("Y");
            if(type=="Circle") {
                double r=Read("R"); if(r<=0) throw new InvalidDataException("Invalid circle radius");
                if(selected) result.Add(new Shape(true,x,y,0,0,r));
            } else if(type=="Rect") {
                double w=Read("W"), h=Read("H"); if(w<=0||h<=0) throw new InvalidDataException("Invalid rectangle");
                if(selected) result.Add(new Shape(false,x,y,w,h,0));
            } else throw new InvalidDataException("Unknown collision type: "+type);
        }
        return result;
    }
}
