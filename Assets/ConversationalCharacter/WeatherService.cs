using System;
using System.Globalization;
using System.Threading;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// Current weather via Open-Meteo (free, no API key for non-commercial use).
/// City name -> coordinates via the geocoding API, then current conditions via the forecast API.
/// Exposed to the LLM as the get_weather tool.
/// </summary>
public class WeatherService
{
    private const string GeocodingUrl = "https://geocoding-api.open-meteo.com/v1/search";
    private const string ForecastUrl = "https://api.open-meteo.com/v1/forecast";

    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>The tool definition to hand to OpenAIService.StreamChatAsync.</summary>
    public ChatTool CreateTool() => new()
    {
        Name = "get_weather",
        Description = "Get the current weather for a city. Use it whenever the user asks about the weather, " +
                      "temperature, rain, or whether to bring a jacket or umbrella.",
        ParametersJson =
            "{\"type\":\"object\",\"properties\":{\"city\":{\"type\":\"string\"," +
            "\"description\":\"City name in English, e.g. Breda or Antwerp\"}},\"required\":[\"city\"]}",
        StatusText = "Checking the weather...",
        Execute = GetCurrentWeatherAsync
    };

    /// <param name="argumentsJson">The tool arguments from the model, e.g. {"city":"Antwerp"}</param>
    public async UniTask<string> GetCurrentWeatherAsync(string argumentsJson, CancellationToken ct)
    {
        WeatherArguments arguments = JsonUtility.FromJson<WeatherArguments>(argumentsJson);
        if (string.IsNullOrWhiteSpace(arguments?.city))
            return "No city was given.";

        string geocodeJson = await GetAsync(
            $"{GeocodingUrl}?name={UnityWebRequest.EscapeURL(arguments.city)}&count=1&language=en&format=json", ct);
        GeocodeResponse geocode = JsonUtility.FromJson<GeocodeResponse>(geocodeJson);

        if (geocode?.results == null || geocode.results.Length == 0)
            return $"Could not find a place called {arguments.city}.";

        GeocodeResult place = geocode.results[0];
        string latitude = place.latitude.ToString(CultureInfo.InvariantCulture);   // Dutch locale would write a comma
        string longitude = place.longitude.ToString(CultureInfo.InvariantCulture);

        string forecastJson = await GetAsync(
            $"{ForecastUrl}?latitude={latitude}&longitude={longitude}" +
            "&current=temperature_2m,apparent_temperature,relative_humidity_2m,weather_code,wind_speed_10m&timezone=auto", ct);
        CurrentWeather current = JsonUtility.FromJson<ForecastResponse>(forecastJson)?.current;

        if (current == null)
            return $"No current weather available for {place.name}.";

        return string.Format(CultureInfo.InvariantCulture,
            "{0}, {1}: {2:0.#} degrees Celsius, feels like {3:0.#}, {4}, wind {5:0} km/h, humidity {6:0} percent.",
            place.name, place.country, current.temperature_2m, current.apparent_temperature,
            Describe(current.weather_code), current.wind_speed_10m, current.relative_humidity_2m);
    }

    private async UniTask<string> GetAsync(string url, CancellationToken ct)
    {
        using UnityWebRequest request = UnityWebRequest.Get(url);
        request.timeout = TimeoutSeconds;

        try
        {
            await request.SendWebRequest().ToUniTask(cancellationToken: ct);
        }
        catch (UnityWebRequestException)
        {
            throw new Exception($"Weather request failed ({request.error}, code {request.responseCode})");
        }

        return request.downloadHandler.text;
    }

    /// <summary>WMO weather interpretation codes, as used by Open-Meteo.</summary>
    private static string Describe(int code) => code switch
    {
        0 => "clear sky",
        1 => "mainly clear",
        2 => "partly cloudy",
        3 => "overcast",
        45 or 48 => "fog",
        51 or 53 or 55 => "drizzle",
        56 or 57 => "freezing drizzle",
        61 => "light rain",
        63 => "rain",
        65 => "heavy rain",
        66 or 67 => "freezing rain",
        71 => "light snow",
        73 => "snow",
        75 => "heavy snow",
        77 => "snow grains",
        80 or 81 or 82 => "rain showers",
        85 or 86 => "snow showers",
        95 => "thunderstorm",
        96 or 99 => "thunderstorm with hail",
        _ => "unknown conditions"
    };

    [Serializable]
    private class WeatherArguments
    {
        public string city;
    }

    [Serializable]
    private class GeocodeResponse
    {
        public GeocodeResult[] results;
    }

    [Serializable]
    private class GeocodeResult
    {
        public string name;
        public string country;
        public float latitude;
        public float longitude;
    }

    [Serializable]
    private class ForecastResponse
    {
        public CurrentWeather current;
    }

    [Serializable]
    private class CurrentWeather
    {
        public float temperature_2m;
        public float apparent_temperature;
        public float relative_humidity_2m;
        public int weather_code;
        public float wind_speed_10m;
    }
}
