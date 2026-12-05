<?php

use Azuriom\Plugin\MagcentLauncher\Controllers\Api\ProfileController;
use Illuminate\Routing\Middleware\ThrottleRequests;
use Illuminate\Support\Facades\Route;

// All requests come from one address (the GML server), the key protects the route instead.
Route::get('/profile/{name}', [ProfileController::class, 'show'])
    ->withoutMiddleware(ThrottleRequests::class.':api')
    ->name('profile');
