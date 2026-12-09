using System;
namespace Game.MapCore;
public static class ObjectShadow
{
    public static void CastLayer(float x,float y,float rx,float ry,float cast,float t,out float cx,out float cy,out float ex,out float ey)
    {
        ex=rx*(1.12f-.40f*t)+cast*.22f; ey=ry*(1.18f-.45f*t);
        cx=x+cast*.72f; cy=y+cast*.24f;
    }
    public static bool IsBuilding(string sprite) { return sprite.StartsWith("shop_") || sprite.StartsWith("house_") || sprite == "spring_pavilion_01" || sprite == "spring_fountain_01" || sprite == "training_camp" || sprite == "training_camp_premium3" || sprite == "summer_pavilion_01" || sprite == "summer_pavilion_01_premium3" || sprite == "summer_fountain_01" || sprite == "summer_fountain_01_premium3" || sprite == "summer_ruins_01"; }
    public static bool NoShadow(string sprite) { return string.IsNullOrEmpty(sprite) || (sprite.StartsWith("summer_waterfall_") || sprite.StartsWith("spring_waterfall_")) || sprite == "summer_lilypad" || sprite == "summer_wildflower" || sprite == "summer_reed" || sprite == "tuft_summer" || sprite == "mushrooms_summer" || sprite == "tuft" || sprite == "mushrooms" || sprite.StartsWith("flowers_") || sprite.StartsWith("spring_blossom_") || sprite == "spring_flowerbed_01" || sprite == "campfire" || sprite == "training_yard"; }
}
