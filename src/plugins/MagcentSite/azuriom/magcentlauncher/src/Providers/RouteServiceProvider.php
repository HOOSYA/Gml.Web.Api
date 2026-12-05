<?php

namespace Azuriom\Plugin\MagcentLauncher\Providers;

use Azuriom\Extensions\Plugin\BaseRouteServiceProvider;
use Illuminate\Support\Facades\Route;

class RouteServiceProvider extends BaseRouteServiceProvider
{
    public function loadRoutes()
    {
        Route::prefix('api/'.$this->plugin->id)
            ->middleware('api')
            ->name("{$this->plugin->id}.api.")
            ->group(plugin_path($this->plugin->id.'/routes/api.php'));
    }
}
